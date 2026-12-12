param(
    [ValidateSet('Install', 'Restore')][string]$Operation = 'Install',
    [Parameter(Mandatory = $true)][string]$ProfilePath,
    [string]$ProfileId = '',
    [string]$PackageRoot = '',
    [string]$BackupFolder = '',
    [string]$BlockWindowsUpdate = 'true',
    [string]$SuppressAdrenalin = 'true',
    [string]$RelaunchExecutable = '',
    [string]$LogPath = '',
    [string]$Language = 'en-US',
    [string]$BridgePath = '',
    [string]$ResultPath = '',
    [switch]$NoUi
)

# Detached worker for operations that swap the display driver. The WinUI app
# closes first (its compositor does not survive the swap); this script shows a
# plain GDI progress window that does, streams every line System-Bridge.ps1
# prints into that window and the log, saves the result for the app and then
# reopens the app.
#
# When the operation ends with the display adapter not running, nothing can draw
# the screen any more (on this hardware the picture simply freezes), so nobody
# can read the result or press a button. In that case the worker restarts
# Windows by itself after a short countdown.
#
# NOTE: Windows PowerShell 5.1 reads a script without a byte-order mark as ANSI.
# Keep this file pure ASCII; translated text comes from Resources\Localization.

$ErrorActionPreference = 'Stop'
$utf8 = New-Object Text.UTF8Encoding($false)
if ([string]::IsNullOrWhiteSpace($ResultPath)) {
    $ResultPath = Join-Path $env:LOCALAPPDATA 'AMD BootCamp Driver Studio\install-result.json'
}
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    # A missing log path must not stop the worker: fall back to the app's daily log.
    $LogPath = Join-Path $env:LOCALAPPDATA ('AMD BootCamp Driver Studio\Logs\studio-{0}.log' -f (Get-Date -Format 'yyyyMMdd'))
}
# A bridge passed in explicitly is a test double (the app never passes one):
# such a run must never restart the machine it is tested on.
$simulateRestart = (-not [string]::IsNullOrWhiteSpace($BridgePath)) -or ($env:BOOTCAMP_STUDIO_SIMULATE_RESTART -eq '1')
if ([string]::IsNullOrWhiteSpace($BridgePath)) {
    $BridgePath = Join-Path $PSScriptRoot 'System-Bridge.ps1'
}
$autoRestartSeconds = 10
$startedAt = Get-Date

$strings = @{
    'worker.title' = 'AMD Boot Camp Driver Studio'
    'worker.install.heading' = 'Installing the graphics driver'
    'worker.restore.heading' = 'Restoring the backup driver'
    'worker.notice' = 'At the moment the driver is swapped the screen may flicker or appear frozen. If it does not come back, Windows restarts by itself, so wait and do not press the power button.'
    'worker.stepProgress' = 'Step {0} of {1}'
    'worker.elapsed' = 'Elapsed {0}'
    'worker.step.starting' = 'Starting'
    'worker.step.validate' = 'Checking the package and signatures'
    'worker.step.backup' = 'Backing up the current driver'
    'worker.step.stage' = 'Copying the new driver into the Windows driver store (about a minute)'
    'worker.step.remove' = 'Removing the previous driver package'
    'worker.step.install' = 'Swapping the driver (the screen may freeze or go black for a moment)'
    'worker.step.verify' = 'Waiting for Windows to bind the new driver'
    'worker.step.registry' = 'Applying Boot Camp settings'

    'worker.step.rollback' = 'Installation failed. Restoring the previous driver'
    'worker.step.restore-stage' = 'Copying the backup driver into the Windows driver store'
    'worker.step.restore-install' = 'Swapping to the backup driver (the screen may freeze or go black for a moment)'
    'worker.step.restore-registry' = 'Restoring registry values'
    'worker.step.done' = 'Finishing'
    'worker.result.installActive' = 'The driver was installed'
    'worker.result.installActiveDetail' = 'Driver {0} is installed and running. Restart Windows so that every setting takes effect.'
    'worker.result.installPending' = 'The driver was installed. Restart Windows to finish'
    'worker.result.installPendingDetail' = 'Driver {0} is installed. The display adapter reports problem code {1} for now, which is normal right after a driver swap. Restart Windows, then open the Studio to confirm the result. If the screen does not work properly afterwards, use Backups > Restore.'
    'worker.result.installRolledBack' = 'Installation failed. The previous driver was restored'
    'worker.result.installRolledBackDetail' = 'Restart Windows so the restored driver starts cleanly.'
    'worker.result.installFailed' = 'Installation failed. The current driver was not changed'
    'worker.result.rollbackFailed' = 'Installation failed and the previous driver could not be restored'
    'worker.result.rollbackFailedDetail' = 'Open the Studio and use Backups > Restore. Backup folder: {0}'
    'worker.result.restoreDone' = 'The backup driver was restored'
    'worker.result.restoreDoneDetail' = 'Restart Windows so the restored driver starts cleanly.'
    'worker.result.restoreFailed' = 'The backup could not be restored'
    'worker.result.reason' = 'Reason: {0}'
    'worker.autoRestart' = 'Windows restarts automatically in {0} seconds. Keep waiting even if the screen is frozen.'
    'worker.autoRestartCancelled' = 'The automatic restart was cancelled. Select Restart now when you are ready.'
    'worker.button.cancelRestart' = 'Cancel automatic restart'
    'worker.button.restart' = 'Restart now'
    'worker.button.openLog' = 'Open log'
    'worker.button.close' = 'Back to Studio'
    'worker.restartConfirm' = 'Restart Windows now? Save your work in other apps first.'
}
try {
    if ($Language -match '^[A-Za-z]{2}-[A-Za-z]{2}$') {
        $localizationFile = Join-Path (Split-Path -Parent $PSScriptRoot) "Resources\Localization\$Language.json"
        if (Test-Path -LiteralPath $localizationFile) {
            $localized = [IO.File]::ReadAllText($localizationFile, [Text.Encoding]::UTF8) | ConvertFrom-Json
            foreach ($property in $localized.PSObject.Properties) {
                if ($property.Name -like 'worker.*' -and -not [string]::IsNullOrWhiteSpace([string]$property.Value)) {
                    $strings[$property.Name] = [string]$property.Value
                }
            }
        }
    }
} catch {
    # The built-in English text above is used.
}

function T([string]$Key) {
    if ($strings.ContainsKey($Key)) { return $strings[$Key] }
    return $Key
}

$stepOrder = if ($Operation -eq 'Restore') {
    @('validate', 'restore-stage', 'restore-install', 'restore-registry')
} else {
    @('validate', 'backup', 'stage', 'install', 'verify', 'registry')
}

$state = @{
    Step = 'starting'
    BackupFolder = $BackupFolder
    RebootRequired = $false
    ProblemCode = 0
    ActiveDriverVersion = ''
    BridgeError = ''
    InstallError = ''
    RolledBack = $false
    RollbackFailed = $false
    ErrorLines = New-Object 'System.Collections.Generic.List[string]'
    Finished = $false
    ExitCode = 1
    Success = $false
    Message = ''
    Error = ''
    RestartRequested = $false
    Countdown = 0
}
$ui = @{}

# Restarts Windows. $Forced closes programs without asking: it is used only for
# the automatic restart, where the screen is frozen and nobody could answer a
# "save your work?" prompt that would otherwise block the restart for good.
function Invoke-WindowsRestart([bool]$Forced) {
    $state.RestartRequested = $true
    if ($simulateRestart) {
        Write-WorkerLog 'WARN' "RESTART_SIMULATED=$(if ($Forced) { 'Forced' } else { 'Normal' }) (test run: Windows is not restarted)"
        return
    }
    $arguments = if ($Forced) { @('/r', '/f', '/t', '0') } else { @('/r', '/t', '5') }
    Write-WorkerLog 'WARN' "Restarting Windows: shutdown.exe $($arguments -join ' ')"
    try {
        Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\shutdown.exe') -ArgumentList $arguments -WindowStyle Hidden
    } catch {
        Write-WorkerLog 'ERROR' "Windows could not be restarted: $($_.Exception.Message)"
    }
}

# True when the operation changed the display driver and the adapter is not
# running afterwards, which is the state in which the screen no longer updates.
function Test-AutoRestartNeeded {
    if (-not $state.RebootRequired) { return $false }
    return ($state.ProblemCode -ne 0) -or [bool]$state.RollbackFailed
}

function Write-WorkerLog([string]$Level, [string]$Message) {
    try {
        $folder = Split-Path -Parent $LogPath
        if (-not (Test-Path -LiteralPath $folder)) {
            New-Item -ItemType Directory -Path $folder -Force | Out-Null
        }
        $line = '[{0}] [{1}] {2}{3}' -f (Get-Date -Format 'HH:mm:ss'), $Level, $Message, [Environment]::NewLine
        [IO.File]::AppendAllText($LogPath, $line, $utf8)
    } catch {
        # Logging must never interrupt a driver operation.
    }
}

function Add-UiLine([string]$Text) {
    if (-not $ui.ContainsKey('Log')) { return }
    try {
        $box = $ui.Log
        if ($box.TextLength -gt 60000) { $box.Text = $box.Text.Substring($box.TextLength - 40000) }
        $box.AppendText($Text + [Environment]::NewLine)
    } catch {}
}

function Get-StepText([string]$Step) {
    $text = T "worker.step.$Step"
    $index = [Array]::IndexOf($stepOrder, $Step)
    if ($index -ge 0) {
        return ((T 'worker.stepProgress') -f ($index + 1), $stepOrder.Count) + ' - ' + $text
    }
    return $text
}

function Set-Step([string]$Step) {
    $state.Step = $Step
    $text = Get-StepText $Step
    Write-WorkerLog 'INFO' "== $text"
    Add-UiLine "== $text"
    if ($ui.ContainsKey('Step')) { try { $ui.Step.Text = $text } catch {} }
}

function Receive-OutputLine([string]$Line) {
    if ([string]::IsNullOrWhiteSpace($Line)) { return }
    if ($Line -match '^STEP=(.+)$') { Set-Step $Matches[1].Trim(); return }

    Write-WorkerLog 'INFO' $Line
    Add-UiLine $Line
    if ($Line -match '^BACKUP_FOLDER=(.+)$') { $state.BackupFolder = $Matches[1].Trim() }
    elseif ($Line -match '^BACKUP=(.+)$') { if ($Matches[1].Trim() -ne 'NONE' -and $Matches[1] -notlike 'Skipped*') { $state.BackupFolder = $Matches[1].Trim() } }
    elseif ($Line -match '^REBOOT_REQUIRED=1') { $state.RebootRequired = $true }
    elseif ($Line -match '^PROBLEM_CODE=(\d+)') { $state.ProblemCode = [int]$Matches[1] }
    elseif ($Line -match '^ACTIVE_DRIVER_VERSION=(.*)$') { $state.ActiveDriverVersion = $Matches[1].Trim() }
    elseif ($Line -match '^INSTALL_ERROR=(.*)$') { $state.InstallError = $Matches[1].Trim() }
    elseif ($Line -match '^ERROR=(.*)$') { $state.BridgeError = $Matches[1].Trim() }
    elseif ($Line -match '^ROLLBACK=(Restored|RemovedNewDriver)') { $state.RolledBack = $true }
    elseif ($Line -match '^ROLLBACK=Failed') { $state.RollbackFailed = $true }
}

function Receive-ErrorLine([string]$Line) {
    if ([string]::IsNullOrWhiteSpace($Line)) { return }
    Write-WorkerLog 'WARN' $Line
    Add-UiLine $Line
    if ($state.ErrorLines.Count -lt 20) { $state.ErrorLines.Add($Line.Trim()) }
}

function ConvertTo-Argument([string]$Value) {
    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }
    $escaped = $Value -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

function Read-Pending($Channel, [scriptblock]$Handler) {
    $count = 0
    while (-not $Channel.Done -and $Channel.Task.IsCompleted -and $count -lt 200) {
        if ($Channel.Task.IsFaulted -or $Channel.Task.IsCanceled) { $Channel.Done = $true; break }
        $line = $Channel.Task.Result
        if ($null -eq $line) { $Channel.Done = $true; break }
        & $Handler $line
        $Channel.Task = $Channel.Reader.ReadLineAsync()
        $count++
    }
}

function Save-Result {
    try {
        $folder = Split-Path -Parent $ResultPath
        if (-not (Test-Path -LiteralPath $folder)) {
            New-Item -ItemType Directory -Path $folder -Force | Out-Null
        }
        # Dates are written as ISO 8601 strings: ConvertTo-Json in Windows
        # PowerShell 5.1 would otherwise emit "\/Date(...)\/" values that the
        # app cannot read.
        $result = [ordered]@{
            Operation = $Operation
            ProfileId = $ProfileId
            PackageRoot = $PackageRoot
            LogPath = $LogPath
            BackupFolder = [string]$state.BackupFolder
            Success = [bool]$state.Success
            ExitCode = [int]$state.ExitCode
            Message = [string]$state.Message
            Error = [string]$state.Error
            RebootRequired = [bool]$state.RebootRequired
            ProblemCode = [int]$state.ProblemCode
            ActiveDriverVersion = [string]$state.ActiveDriverVersion
            RolledBack = [bool]$state.RolledBack
            RollbackFailed = [bool]$state.RollbackFailed
            StartedAt = $startedAt.ToString('o')
            CompletedAt = (Get-Date).ToString('o')
        }
        [IO.File]::WriteAllText($ResultPath, ($result | ConvertTo-Json), $utf8)
    } catch {
        Write-WorkerLog 'ERROR' "The result file could not be written: $($_.Exception.Message)"
    }
}

function Get-ResultText {
    $heading = ''
    $detail = ''
    if ($Operation -eq 'Restore') {
        if ($state.Success) {
            $heading = T 'worker.result.restoreDone'
            $detail = T 'worker.result.restoreDoneDetail'
        } else {
            $heading = T 'worker.result.restoreFailed'
        }
    }
    elseif ($state.Success) {
        if ($state.ProblemCode -ne 0) {
            $heading = T 'worker.result.installPending'
            $detail = (T 'worker.result.installPendingDetail') -f $state.ActiveDriverVersion, $state.ProblemCode
        } else {
            $heading = T 'worker.result.installActive'
            $detail = (T 'worker.result.installActiveDetail') -f $state.ActiveDriverVersion
        }
    }
    elseif ($state.RollbackFailed) {
        $heading = T 'worker.result.rollbackFailed'
        $detail = (T 'worker.result.rollbackFailedDetail') -f $state.BackupFolder
    }
    elseif ($state.RolledBack) {
        $heading = T 'worker.result.installRolledBack'
        $detail = T 'worker.result.installRolledBackDetail'
    }
    else {
        $heading = T 'worker.result.installFailed'
    }
    if (-not $state.Success -and -not [string]::IsNullOrWhiteSpace($state.Error)) {
        $reason = (T 'worker.result.reason') -f $state.Error
        $detail = if ([string]::IsNullOrWhiteSpace($detail)) { $reason } else { $reason + [Environment]::NewLine + $detail }
    }
    return @{ Heading = $heading; Detail = $detail }
}

function Complete-Run([int]$ExitCode, [string]$StartError) {
    if ($state.Finished) { return }
    $state.ExitCode = $ExitCode
    $state.Success = ($ExitCode -eq 0)
    if ($state.Success) {
        $state.Message = "$Operation completed."
        $state.Error = ''
    } else {
        $state.Message = "$Operation failed."
        $errorText = $StartError
        if ([string]::IsNullOrWhiteSpace($errorText)) { $errorText = $state.InstallError }
        if ([string]::IsNullOrWhiteSpace($errorText)) { $errorText = $state.BridgeError }
        if ([string]::IsNullOrWhiteSpace($errorText) -and $state.ErrorLines.Count -gt 0) { $errorText = ($state.ErrorLines -join ' ') }
        if ([string]::IsNullOrWhiteSpace($errorText)) { $errorText = "System-Bridge exited with code $ExitCode." }
        $state.Error = $errorText
        if ($state.RolledBack -or $state.RollbackFailed) { $state.RebootRequired = $true }
    }

    $text = Get-ResultText
    Write-WorkerLog $(if ($state.Success) { 'INFO' } else { 'ERROR' }) $text.Heading
    if (-not [string]::IsNullOrWhiteSpace($text.Detail)) {
        Write-WorkerLog $(if ($state.Success) { 'INFO' } else { 'ERROR' }) ($text.Detail -replace '\s*[\r\n]+\s*', ' ')
    }
    Save-Result
    $state.Finished = $true

    if ($ui.ContainsKey('Form')) {
        try {
            $ui.Timer.Stop()
            $ui.Heading.Text = $text.Heading
            $ui.Heading.ForeColor = if ($state.Success) { [Drawing.Color]::FromArgb(16, 110, 40) } else { [Drawing.Color]::FromArgb(176, 28, 28) }
            $ui.Notice.Text = $text.Detail
            $ui.Step.Text = ''
            $ui.Progress.Style = 'Continuous'
            $ui.Progress.Value = 100
            # A full green bar next to a failure heading would contradict it.
            $ui.Progress.Visible = [bool]$state.Success
            $ui.Elapsed.Text = (T 'worker.elapsed') -f ((Get-Date) - $startedAt).ToString('mm\:ss')
            $ui.Close.Enabled = $true
            $ui.OpenLog.Enabled = $true
            $ui.Restart.Visible = [bool]$state.RebootRequired
            $ui.Form.AcceptButton = if ($state.RebootRequired) { $ui.Restart } else { $ui.Close }
            Add-UiLine ('== ' + $text.Heading)
            if (Test-AutoRestartNeeded) {
                $state.Countdown = $autoRestartSeconds
                $ui.Step.ForeColor = [Drawing.Color]::FromArgb(176, 28, 28)
                $ui.Step.Text = (T 'worker.autoRestart') -f $state.Countdown
                $ui.CancelRestart.Visible = $true
                Write-WorkerLog 'WARN' "AUTO_RESTART=Scheduled:${autoRestartSeconds}s ProblemCode=$($state.ProblemCode) RollbackFailed=$($state.RollbackFailed) (the display adapter is not running, so the screen may be frozen)"
                Add-UiLine ((T 'worker.autoRestart') -f $state.Countdown)
                $ui.CountdownTimer.Start()
            }
            $ui.Form.Activate()
        } catch {
            Write-WorkerLog 'WARN' "The progress window could not be updated: $($_.Exception.Message)"
        }
    }
}

function Invoke-Pump {
    try {
        Read-Pending $stdout { param($line) Receive-OutputLine $line }
        Read-Pending $stderr { param($line) Receive-ErrorLine $line }
        if ($ui.ContainsKey('Elapsed') -and -not $state.Finished) {
            $ui.Elapsed.Text = (T 'worker.elapsed') -f ((Get-Date) - $startedAt).ToString('mm\:ss')
        }
        if (-not $state.Finished -and $process.HasExited -and $stdout.Done -and $stderr.Done) {
            Complete-Run ([int]$process.ExitCode) ''
        }
    } catch {
        Write-WorkerLog 'ERROR' "Worker pump failed: $($_.Exception.Message)"
        if (-not $state.Finished -and $process -and $process.HasExited) { Complete-Run 1 $_.Exception.Message }
    }
}

function New-ProgressWindow {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    try {
        # Windows Forms already carries this import; calling it avoids compiling a
        # P/Invoke wrapper, which would delay the window by a few hundred milliseconds.
        $native = [System.Windows.Forms.Form].Assembly.GetType('System.Windows.Forms.SafeNativeMethods')
        $method = $native.GetMethod('SetProcessDPIAware', [Reflection.BindingFlags]'Public,NonPublic,Static')
        [void]$method.Invoke($null, @())
    } catch {
        try {
            Add-Type -Namespace BootCampStudio -Name NativeMethods -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();'
            [void][BootCampStudio.NativeMethods]::SetProcessDPIAware()
        } catch {
            # Without DPI awareness Windows scales the window; it is merely less sharp.
        }
    }
    [System.Windows.Forms.Application]::EnableVisualStyles()

    $form = New-Object System.Windows.Forms.Form
    $form.Text = T 'worker.title'
    $form.StartPosition = 'CenterScreen'
    $form.FormBorderStyle = 'FixedDialog'
    $form.MaximizeBox = $false
    $form.MinimizeBox = $false
    $form.ShowInTaskbar = $true
    $form.TopMost = $true
    $form.AutoScaleMode = 'None'
    $form.BackColor = [Drawing.Color]::White
    $graphics = $form.CreateGraphics()
    $scale = [Math]::Max(1.0, $graphics.DpiX / 96.0)
    $graphics.Dispose()
    $width = [int](640 * $scale)
    $padding = [int](20 * $scale)
    $form.ClientSize = New-Object Drawing.Size($width, [int](440 * $scale))
    $family = [Drawing.SystemFonts]::MessageBoxFont.FontFamily
    $form.Font = New-Object Drawing.Font($family, 9.5)
    $textWidth = $width - 2 * $padding

    $layout = New-Object System.Windows.Forms.TableLayoutPanel
    $layout.Dock = 'Fill'
    $layout.ColumnCount = 1
    $layout.RowCount = 7
    $layout.Padding = New-Object System.Windows.Forms.Padding($padding)
    [void]$layout.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    foreach ($index in 0..6) {
        if ($index -eq 5) { [void]$layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 100))) }
        else { [void]$layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('AutoSize'))) }
    }

    $gap = [int](10 * $scale)
    $heading = New-Object System.Windows.Forms.Label
    $heading.AutoSize = $true
    $heading.MaximumSize = New-Object Drawing.Size($textWidth, 0)
    $heading.Font = New-Object Drawing.Font($family, 14, [Drawing.FontStyle]::Bold)
    $heading.Text = if ($Operation -eq 'Restore') { T 'worker.restore.heading' } else { T 'worker.install.heading' }
    $heading.Margin = New-Object System.Windows.Forms.Padding(0, 0, 0, $gap)

    $notice = New-Object System.Windows.Forms.Label
    $notice.AutoSize = $true
    $notice.MaximumSize = New-Object Drawing.Size($textWidth, 0)
    $notice.Text = T 'worker.notice'
    $notice.Margin = New-Object System.Windows.Forms.Padding(0, 0, 0, $gap)

    $step = New-Object System.Windows.Forms.Label
    $step.AutoSize = $true
    $step.MaximumSize = New-Object Drawing.Size($textWidth, 0)
    $step.Font = New-Object Drawing.Font($family, 10.5, [Drawing.FontStyle]::Bold)
    $step.Text = T 'worker.step.starting'
    $step.Margin = New-Object System.Windows.Forms.Padding(0, 0, 0, [int](6 * $scale))

    $progress = New-Object System.Windows.Forms.ProgressBar
    $progress.Dock = 'Fill'
    $progress.Height = [int](14 * $scale)
    $progress.Style = 'Marquee'
    $progress.MarqueeAnimationSpeed = 30
    $progress.Margin = New-Object System.Windows.Forms.Padding(0, 0, 0, [int](6 * $scale))

    $elapsed = New-Object System.Windows.Forms.Label
    $elapsed.AutoSize = $true
    $elapsed.ForeColor = [Drawing.Color]::DimGray
    $elapsed.Text = (T 'worker.elapsed') -f '00:00'
    $elapsed.Margin = New-Object System.Windows.Forms.Padding(0, 0, 0, $gap)

    $log = New-Object System.Windows.Forms.TextBox
    $log.Multiline = $true
    $log.ReadOnly = $true
    $log.ScrollBars = 'Vertical'
    $log.WordWrap = $true
    $log.Dock = 'Fill'
    $log.BackColor = [Drawing.Color]::FromArgb(246, 246, 246)
    $log.Font = New-Object Drawing.Font('Consolas', 8.5)
    $log.TabStop = $false
    $log.Margin = New-Object System.Windows.Forms.Padding(0, 0, 0, $gap)

    $buttons = New-Object System.Windows.Forms.FlowLayoutPanel
    $buttons.FlowDirection = 'RightToLeft'
    $buttons.Dock = 'Fill'
    $buttons.AutoSize = $true
    $buttons.WrapContents = $false
    $buttons.Margin = New-Object System.Windows.Forms.Padding(0)

    $buttonPadding = New-Object System.Windows.Forms.Padding([int](12 * $scale), [int](5 * $scale), [int](12 * $scale), [int](5 * $scale))
    $close = New-Object System.Windows.Forms.Button
    $close.Text = T 'worker.button.close'
    $close.AutoSize = $true
    $close.Padding = $buttonPadding
    $close.Enabled = $false
    $close.Add_Click({ $ui.Form.Close() })

    $restart = New-Object System.Windows.Forms.Button
    $restart.Text = T 'worker.button.restart'
    $restart.AutoSize = $true
    $restart.Padding = $buttonPadding
    $restart.Visible = $false
    $restart.Add_Click({
        $answer = [System.Windows.Forms.MessageBox]::Show($ui.Form, (T 'worker.restartConfirm'), (T 'worker.title'),
            [System.Windows.Forms.MessageBoxButtons]::OKCancel, [System.Windows.Forms.MessageBoxIcon]::Question)
        if ($answer -eq [System.Windows.Forms.DialogResult]::OK -and -not $state.RestartRequested) {
            $ui.CountdownTimer.Stop()
            Write-WorkerLog 'WARN' 'Restart requested from the progress window.'
            Invoke-WindowsRestart $false
            $ui.Form.Close()
        }
    })

    $cancelRestart = New-Object System.Windows.Forms.Button
    $cancelRestart.Text = T 'worker.button.cancelRestart'
    $cancelRestart.AutoSize = $true
    $cancelRestart.Padding = $buttonPadding
    $cancelRestart.Visible = $false
    $cancelRestart.Add_Click({
        $ui.CountdownTimer.Stop()
        $ui.CancelRestart.Visible = $false
        $ui.Step.Text = T 'worker.autoRestartCancelled'
        Write-WorkerLog 'WARN' 'The automatic restart was cancelled from the progress window.'
    })

    $openLog = New-Object System.Windows.Forms.Button
    $openLog.Text = T 'worker.button.openLog'
    $openLog.AutoSize = $true
    $openLog.Padding = $buttonPadding
    $openLog.Enabled = $false
    $openLog.Add_Click({
        try { Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\notepad.exe') -ArgumentList (ConvertTo-Argument $LogPath) } catch {}
    })

    [void]$buttons.Controls.Add($close)
    [void]$buttons.Controls.Add($restart)
    [void]$buttons.Controls.Add($cancelRestart)
    [void]$buttons.Controls.Add($openLog)

    [void]$layout.Controls.Add($heading, 0, 0)
    [void]$layout.Controls.Add($notice, 0, 1)
    [void]$layout.Controls.Add($step, 0, 2)
    [void]$layout.Controls.Add($progress, 0, 3)
    [void]$layout.Controls.Add($elapsed, 0, 4)
    [void]$layout.Controls.Add($log, 0, 5)
    [void]$layout.Controls.Add($buttons, 0, 6)
    [void]$form.Controls.Add($layout)

    # The window cannot be closed while the driver is being changed.
    $form.Add_FormClosing({ param($sender, $e) if (-not $state.Finished) { $e.Cancel = $true } })

    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = 150
    $timer.Add_Tick({ Invoke-Pump })

    # Counts down to the automatic restart. A Windows Forms timer keeps running
    # even when nothing is drawn on the screen.
    $countdownTimer = New-Object System.Windows.Forms.Timer
    $countdownTimer.Interval = 1000
    $countdownTimer.Add_Tick({
        try {
            if ($state.RestartRequested) { $ui.CountdownTimer.Stop(); return }
            $state.Countdown = [int]$state.Countdown - 1
            if ($state.Countdown -gt 0) {
                $ui.Step.Text = (T 'worker.autoRestart') -f $state.Countdown
                return
            }
            $ui.CountdownTimer.Stop()
            Invoke-WindowsRestart $true
            $ui.Form.Close()
        } catch {
            Write-WorkerLog 'ERROR' "The automatic restart failed: $($_.Exception.Message)"
        }
    })

    $ui.Form = $form
    $ui.Heading = $heading
    $ui.Notice = $notice
    $ui.Step = $step
    $ui.Progress = $progress
    $ui.Elapsed = $elapsed
    $ui.Log = $log
    $ui.Close = $close
    $ui.Restart = $restart
    $ui.OpenLog = $openLog
    $ui.CancelRestart = $cancelRestart
    $ui.Timer = $timer
    $ui.CountdownTimer = $countdownTimer
}

# --- Run ---------------------------------------------------------------------

if ([string]::IsNullOrWhiteSpace($ProfileId)) {
    try { $ProfileId = [string](Get-Content -LiteralPath $ProfilePath -Raw -Encoding UTF8 | ConvertFrom-Json).id } catch { $ProfileId = '' }
}
try {
    if (Test-Path -LiteralPath $ResultPath) { Remove-Item -LiteralPath $ResultPath -Force -ErrorAction SilentlyContinue }
} catch {}

if (-not $NoUi) {
    try { New-ProgressWindow }
    catch {
        $ui.Clear()
        Write-WorkerLog 'WARN' "The progress window is unavailable: $($_.Exception.Message)"
    }
}

Write-WorkerLog 'INFO' "Detached $Operation worker started. The app was closed first because its window cannot survive a display driver swap."

$process = $null
$stdout = @{ Done = $true }
$stderr = @{ Done = $true }
$startError = ''
try {
    if (-not (Test-Path -LiteralPath $BridgePath)) { throw "System-Bridge.ps1 was not found: $BridgePath" }
    $arguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $BridgePath,
        '-Action', $Operation, '-ProfilePath', $ProfilePath)
    if ($Operation -eq 'Restore') {
        $arguments += @('-BackupFolder', $BackupFolder)
    } else {
        $arguments += @('-PackageRoot', $PackageRoot, '-BlockWindowsUpdate', $BlockWindowsUpdate, '-SuppressAdrenalin', $SuppressAdrenalin)
    }
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $startInfo.Arguments = (($arguments | ForEach-Object { ConvertTo-Argument ([string]$_) }) -join ' ')
    $startInfo.WorkingDirectory = Split-Path -Parent $BridgePath
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
    $startInfo.StandardErrorEncoding = [Text.Encoding]::UTF8
    $process = [System.Diagnostics.Process]::Start($startInfo)
    $stdout = @{ Reader = $process.StandardOutput; Task = $process.StandardOutput.ReadLineAsync(); Done = $false }
    $stderr = @{ Reader = $process.StandardError; Task = $process.StandardError.ReadLineAsync(); Done = $false }
} catch {
    $startError = $_.Exception.Message
    Write-WorkerLog 'ERROR' "The operation could not be started: $startError"
}

if ($startError) {
    Complete-Run 1 $startError
}

if ($ui.ContainsKey('Form')) {
    if (-not $state.Finished) { $ui.Timer.Start() }
    [System.Windows.Forms.Application]::Run($ui.Form)
} else {
    while (-not $state.Finished) {
        Invoke-Pump
        Start-Sleep -Milliseconds 100
    }
    if (Test-AutoRestartNeeded) {
        if ($NoUi) {
            Write-WorkerLog 'WARN' 'AUTO_RESTART=SkippedNoUi'
        } else {
            # The progress window could not be created, but the screen is just as
            # frozen: restart all the same.
            Write-WorkerLog 'WARN' "AUTO_RESTART=Scheduled:${autoRestartSeconds}s ProblemCode=$($state.ProblemCode) RollbackFailed=$($state.RollbackFailed) (no progress window)"
            Start-Sleep -Seconds $autoRestartSeconds
            Invoke-WindowsRestart $true
        }
    }
}

if (-not $state.RestartRequested -and -not [string]::IsNullOrWhiteSpace($RelaunchExecutable)) {
    try {
        Start-Process -FilePath $RelaunchExecutable -WorkingDirectory (Split-Path -Parent $RelaunchExecutable)
        Write-WorkerLog 'INFO' 'AMD Boot Camp Driver Studio was reopened.'
    }
    catch {
        Write-WorkerLog 'ERROR' "The app could not be reopened: $($_.Exception.Message)"
    }
}

exit $(if ($state.Success) { 0 } else { 1 })
