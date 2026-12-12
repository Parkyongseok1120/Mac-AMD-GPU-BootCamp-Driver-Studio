param(
    [Parameter(Mandatory = $true)][ValidateSet('Status','EnableTestSigning','DisableTestSigning','ConfigureDefaults','Install','Restore','RemoveCertificate')][string]$Action,
    [Parameter(Mandatory = $true)][string]$ProfilePath,
    [string]$PackageRoot,
    [string]$BackupFolder,
    [string]$BlockWindowsUpdate = 'true',
    [string]$SuppressAdrenalin = 'true'
)

# NOTE: Windows PowerShell 5.1 reads a script without a byte-order mark as ANSI.
# Keep this file pure ASCII.

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
$utf8NoBom = New-Object Text.UTF8Encoding($false)
$profile = Get-Content -LiteralPath $ProfilePath -Raw -Encoding UTF8 | ConvertFrom-Json
$hardwareId = [string]$profile.supportedHardwareIds[0]
$script:classNative = $null
$script:classPath = $null
$script:updateSuppressNames = @('Notify_DriverUpdate_hide', 'driverupdate_ui_component_na', 'driverupdate_runtime_component_na')
$script:devicePropertyKeys = @(
    'DEVPKEY_Device_DriverVersion', 'DEVPKEY_Device_DriverInfPath', 'DEVPKEY_Device_Driver',
    'DEVPKEY_Device_Service', 'DEVPKEY_Device_ProblemCode', 'DEVPKEY_Device_ProblemStatus',
    'DEVPKEY_Device_DriverDate', 'DEVPKEY_Device_DriverProvider', 'DEVPKEY_Device_IsRebootRequired')

# Problem codes that a restart cannot fix: not configured (1), reinstall (18),
# no driver (28), driver failed to load (39), blocked (48), unsigned (52).
$script:fatalProblemCodes = @(1, 18, 28, 39, 48, 52)

# Progress and result lines go straight to stdout (never the pipeline) so they
# are flushed immediately and cannot leak into a function's return value.
function Write-Line([string]$Text) { [Console]::Out.WriteLine($Text) }
function Write-Step([string]$Id) { Write-Line "STEP=$Id" }

trap {
    $message = ([string]$_.Exception.Message) -replace '\s*[\r\n]+\s*', ' '
    [Console]::Out.WriteLine("ERROR=$message")
    [Console]::Error.WriteLine($message)
    exit 1
}

# Runs a console tool, relays everything it prints and returns its exit code.
# A bare `tool 2>&1` under $ErrorActionPreference = 'Stop' turns the first
# stderr line into a terminating error (reg.exe even prints its success text
# to stderr), so the preference is relaxed for the duration of the call.
function Invoke-Native {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @(),
        [int[]]$SuccessCodes = @(0),
        [string]$Operation = ''
    )
    $label = if ([string]::IsNullOrWhiteSpace($Operation)) { $FilePath } else { $Operation }
    Write-Line ("> {0} {1}" -f $FilePath, ($Arguments -join ' '))
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $lines = @()
    $code = -1
    try {
        $lines = @(& $FilePath @Arguments 2>&1 | ForEach-Object { [string]$_ })
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }
    $script:lastNativeOutput = $lines
    foreach ($line in $lines) {
        if (-not [string]::IsNullOrWhiteSpace($line)) { Write-Line ('  | ' + $line.TrimEnd()) }
    }
    Write-Line ("  = exit code {0}" -f $code)
    if ($SuccessCodes -notcontains $code) { throw "$label failed with exit code $code." }
    return $code
}

# pnputil exit codes that mean "done": 0, 3010 (restart needed) and 259 (nothing
# left to do, the package is already in the store or already on the device).
$script:pnputilDone = @(0, 259, 3010)
$script:lastNativeOutput = @()

# Copies a driver package into the Windows driver store WITHOUT touching any
# device and returns the name Windows published it under (oemNN.inf). The name
# is taken from the tool's output by pattern, so it works in any display language.
function Add-DriverPackage([string]$InfPath, [string]$Operation) {
    $null = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/add-driver', $InfPath) `
        -SuccessCodes $script:pnputilDone -Operation $Operation
    $published = ''
    foreach ($line in $script:lastNativeOutput) {
        # The published name is the last one printed; the first line names the source file.
        if ([string]$line -match '(oem\d+\.inf)\s*$') { $published = $Matches[1].ToLowerInvariant() }
    }
    return $published
}

# True when the device runs the package that was just staged. The version alone
# is not enough: a package prepared again carries the same version under a
# different published name.
function Test-DriverBound($Gpu, [string]$ExpectedVersion, [string]$ExpectedInf) {
    if (-not $Gpu) { return $false }
    if ([string](Get-CurrentDriverVersion $Gpu) -ne $ExpectedVersion) { return $false }
    if ([string]::IsNullOrWhiteSpace($ExpectedInf)) { return $true }
    return ([string](Get-CurrentInf $Gpu)) -eq $ExpectedInf
}

# Published names are reused once a package is deleted, so a package is
# identified by the content of its INF before anything is deleted by name.
function Get-InfFingerprint([string]$PublishedName) {
    if ([string]::IsNullOrWhiteSpace($PublishedName)) { return '' }
    $infPath = Join-Path $env:SystemRoot "INF\$PublishedName"
    if (-not (Test-Path -LiteralPath $infPath)) { return '' }
    try { return [string](Get-FileHash -LiteralPath $infPath -Algorithm SHA256).Hash } catch { return '' }
}

# Deletes a package that no device uses any more. Never forced: Windows refuses
# when a device still depends on it, and that refusal is respected.
function Remove-UnusedDriverPackage([string]$PublishedName, [string]$Fingerprint, [string]$Label) {
    if ([string]::IsNullOrWhiteSpace($PublishedName) -or [string]::IsNullOrWhiteSpace($Fingerprint)) { return }
    if ((Get-InfFingerprint $PublishedName) -ne $Fingerprint) {
        Write-Line "$Label=AlreadyGone:$PublishedName"
        return
    }
    try {
        $null = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/delete-driver', $PublishedName) -Operation 'Unused driver package removal'
        Write-Line "$Label=Removed:$PublishedName"
    } catch {
        Write-Line "$Label=Kept:$PublishedName"
    }
}

function Get-Gpu {
    # Fast path: one filtered CIM query plus one batched property read.
    try {
        $filter = "PNPDeviceID LIKE '" + ($hardwareId -replace '\\', '\\') + "%'"
        $entity = Get-CimInstance -ClassName Win32_PnPEntity -Filter $filter -ErrorAction Stop |
            Sort-Object { -not $_.Present } |
            Select-Object -First 1
        if ($entity) {
            $gpu = [pscustomobject]@{
                PNPDeviceID = [string]$entity.PNPDeviceID
                Name = [string]$entity.Name
                ConfigManagerErrorCode = [uint32]$entity.ConfigManagerErrorCode
                Properties = @{}
                PropertiesLoaded = $false
            }
            try {
                $result = Invoke-CimMethod -InputObject $entity -MethodName GetDeviceProperties `
                    -Arguments @{ devicePropertyKeys = [string[]]$script:devicePropertyKeys } -ErrorAction Stop
                foreach ($property in $result.deviceProperties) {
                    if ($null -ne $property.Data) { $gpu.Properties[[string]$property.KeyName] = $property.Data }
                }
                $gpu.PropertiesLoaded = $true
            } catch {
                # The per-property fallbacks below still work.
            }
            return $gpu
        }
    } catch {
        # Some hardened systems block CIM even though the device-specific PnP
        # cmdlets remain available.
    }

    try {
        $pnp = Get-PnpDevice -Class Display -PresentOnly -ErrorAction Stop |
            Where-Object { $_.InstanceId -like ($hardwareId + '*') } |
            Select-Object -First 1
        if ($pnp) {
            $problem = 0
            try {
                $problem = [uint32](Get-PnpDeviceProperty -InstanceId $pnp.InstanceId -KeyName 'DEVPKEY_Device_ProblemCode' -ErrorAction Stop).Data
            } catch {}
            return [pscustomobject]@{
                PNPDeviceID = [string]$pnp.InstanceId
                Name = [string]$pnp.FriendlyName
                ConfigManagerErrorCode = $problem
                Properties = @{}
                PropertiesLoaded = $false
            }
        }
    } catch {
        # Fall through to the registry-backed lookup below.
    }

    $enumName = $hardwareId -replace '^PCI\\', ''
    $parent = Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Enum\PCI' -ErrorAction Stop |
        Where-Object { $_.PSChildName -like ($enumName + '*') } |
        Select-Object -First 1
    if (-not $parent) { return $null }
    $instance = Get-ChildItem $parent.PSPath -ErrorAction Stop | Select-Object -First 1
    if (-not $instance) { return $null }
    $properties = Get-ItemProperty $instance.PSPath -ErrorAction Stop
    $name = [string]$properties.FriendlyName
    if ([string]::IsNullOrWhiteSpace($name)) {
        $name = ([string]$properties.DeviceDesc -split ';')[-1]
    }
    $problem = if ($null -ne $properties.Problem) { [uint32]$properties.Problem } else { 0 }
    [pscustomobject]@{
        PNPDeviceID = "PCI\$($parent.PSChildName)\$($instance.PSChildName)"
        Name = $name
        ConfigManagerErrorCode = $problem
        Properties = @{}
        PropertiesLoaded = $false
    }
}

function Require-Gpu {
    $gpu = Get-Gpu
    if (-not $gpu) { throw "Supported GPU was not found: $hardwareId" }
    return $gpu
}

function Get-DeviceProperty($Gpu, [string]$KeyName) {
    if ($Gpu.Properties.ContainsKey($KeyName)) { return $Gpu.Properties[$KeyName] }
    if ($Gpu.PropertiesLoaded) { return $null }
    try { return (Get-PnpDeviceProperty -InstanceId $Gpu.PNPDeviceID -KeyName $KeyName -ErrorAction Stop).Data }
    catch { return $null }
}

function Get-EnumProperties($Gpu) {
    $parts = [string]$Gpu.PNPDeviceID -split '\\', 3
    if ($parts.Count -ne 3 -or $parts[0] -ne 'PCI') { return $null }
    $path = "HKLM:\SYSTEM\CurrentControlSet\Enum\PCI\$($parts[1])\$($parts[2])"
    Get-ItemProperty $path -ErrorAction Stop
}

function Get-DriverKey($Gpu) {
    $value = [string](Get-DeviceProperty $Gpu 'DEVPKEY_Device_Driver')
    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }
    return [string](Get-EnumProperties $Gpu).Driver
}

function Get-ClassKeyValue($Gpu, [string]$Name) {
    $driverKey = Get-DriverKey $Gpu
    if ([string]::IsNullOrWhiteSpace($driverKey)) { return $null }
    return (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Control\Class\$driverKey" -ErrorAction SilentlyContinue).$Name
}

# The device property store is authoritative. The class-key copies (InfPath,
# DriverVersion) are only a fallback: they can be stale after a registry import.
function Get-CurrentInf($Gpu) {
    $value = [string](Get-DeviceProperty $Gpu 'DEVPKEY_Device_DriverInfPath')
    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }
    return [string](Get-ClassKeyValue $Gpu 'InfPath')
}

function Get-CurrentDriverVersion($Gpu) {
    $value = [string](Get-DeviceProperty $Gpu 'DEVPKEY_Device_DriverVersion')
    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }
    return [string](Get-ClassKeyValue $Gpu 'DriverVersion')
}

function Get-CurrentDriverService($Gpu) {
    $value = [string](Get-DeviceProperty $Gpu 'DEVPKEY_Device_Service')
    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }
    return [string](Get-EnumProperties $Gpu).Service
}

function Get-ProblemCode($Gpu) {
    $value = Get-DeviceProperty $Gpu 'DEVPKEY_Device_ProblemCode'
    if ($null -ne $value) { return [uint32]$value }
    return [uint32]$Gpu.ConfigManagerErrorCode
}

function Get-ProblemStatusText($Gpu) {
    $value = Get-DeviceProperty $Gpu 'DEVPKEY_Device_ProblemStatus'
    if ($null -eq $value) { return '' }
    try { return ('0x{0:X8}' -f ([int64]$value -band 0xFFFFFFFFL)) } catch { return '' }
}

function Initialize-DisplayClassPaths($Gpu) {
    $driverKey = Get-DriverKey $Gpu
    if ([string]::IsNullOrWhiteSpace([string]$driverKey) -or [string]$driverKey -notmatch '^\{4d36e968-e325-11ce-bfc1-08002be10318\}\\\d{4}$') {
        throw "The active display-class registry instance could not be resolved: $driverKey"
    }
    $script:classNative = "HKLM\SYSTEM\CurrentControlSet\Control\Class\$driverKey"
    $script:classPath = "HKLM:\SYSTEM\CurrentControlSet\Control\Class\$driverKey"
}

function Try-InitializeDisplayClassPaths($Gpu) {
    try {
        Initialize-DisplayClassPaths $Gpu
        return $true
    } catch {
        $script:classNative = $null
        $script:classPath = $null
        Write-Line "DISPLAY_CLASS=NotReady:$($_.Exception.Message)"
        return $false
    }
}

function Test-SecureBoot {
    try { return [bool](Confirm-SecureBootUEFI -ErrorAction Stop) }
    catch {
        $registryValue = Get-ItemPropertyValue 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State' -Name UEFISecureBootEnabled -ErrorAction SilentlyContinue
        if ($null -ne $registryValue) { return [bool]$registryValue }
        # Legacy BIOS and firmware without Secure Boot report "not supported".
        # The exception type is checked because the message text is localized.
        if ($_.Exception -is [PlatformNotSupportedException] -or $_.Exception.Message -match 'not supported') { return $false }
        throw
    }
}

function Resolve-SafeChild([string]$Root, [string]$Relative) {
    if ([IO.Path]::IsPathRooted($Relative) -or $Relative -split '[\\/]' -contains '..') { throw "Unsafe relative path: $Relative" }
    $rootFull = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    $full = [IO.Path]::GetFullPath((Join-Path $Root ($Relative -replace '/', '\')))
    if (-not $full.StartsWith($rootFull, [StringComparison]::OrdinalIgnoreCase)) { throw "Path escaped package root: $Relative" }
    return $full
}

function Enable-TestSigning {
    if (Test-SecureBoot) { throw 'Secure Boot is enabled. Select No Security in macOS Startup Security Utility first.' }
    $null = Invoke-Native -FilePath 'bcdedit.exe' -Arguments @('/set', 'testsigning', 'on') -Operation 'BCDEdit'
}

function Disable-TestSigning {
    $null = Invoke-Native -FilePath 'bcdedit.exe' -Arguments @('/set', 'testsigning', 'off') -Operation 'BCDEdit'
}

function Test-CurrentBootTestSigning {
    $options = [string](Get-ItemPropertyValue 'HKLM:\SYSTEM\CurrentControlSet\Control' `
        -Name SystemStartOptions -ErrorAction SilentlyContinue)
    return ($options -split '\s+') -contains 'TESTSIGNING'
}

function Test-MicrosoftWhcpCatalog([string]$CatalogPath) {
    if (-not (Test-Path -LiteralPath $CatalogPath)) { return $false }
    $sig = Get-AuthenticodeSignature -LiteralPath $CatalogPath
    return ($sig.Status -eq 'Valid' -and $sig.SignerCertificate.Subject -like 'CN=Microsoft Windows Hardware Compatibility Publisher*')
}

function Test-LocalCertificateTrusted([string]$Subject) {
    if ([string]::IsNullOrWhiteSpace($Subject)) { return $false }
    $now = Get-Date
    foreach ($store in 'Root', 'TrustedPublisher') {
        $match = Get-ChildItem "Cert:\LocalMachine\$store" -ErrorAction SilentlyContinue |
            Where-Object { $_.Subject -eq $Subject -and $_.NotAfter -gt $now } |
            Select-Object -First 1
        if (-not $match) { return $false }
    }
    return $true
}

function Apply-ProfileRegistry {
    foreach ($setting in $profile.registrySettings) {
        switch ([string]$setting.root) {
            'DisplayClass' { $base = $classPath }
            default { throw "Unknown registry root alias: $($setting.root)" }
        }
        $path = if ([string]::IsNullOrWhiteSpace([string]$setting.subKey)) { $base } else { Join-Path $base ([string]$setting.subKey) }
        if (-not (Test-Path $path)) { New-Item -Path $path -Force | Out-Null }
        if ([string]$setting.kind -eq 'DWord') {
            Set-ItemProperty -Path $path -Name ([string]$setting.name) -Type DWord -Value ([int]$setting.value)
        } else {
            Set-ItemProperty -Path $path -Name ([string]$setting.name) -Type String -Value ([string]$setting.value)
        }
    }
}

function Set-UpdateBlocks {
    if ([bool]::Parse($BlockWindowsUpdate)) {
        $wu = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
        $ds = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching'
        if (-not (Test-Path $wu)) { New-Item -Path $wu -Force | Out-Null }
        Set-ItemProperty -Path $wu -Name ExcludeWUDriversInQualityUpdate -Type DWord -Value 1
        if (-not (Test-Path $ds)) { New-Item -Path $ds -Force | Out-Null }
        Set-ItemProperty -Path $ds -Name SearchOrderConfig -Type DWord -Value 0
    } else {
        Remove-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' -Name ExcludeWUDriversInQualityUpdate -ErrorAction SilentlyContinue
        Remove-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching' -Name SearchOrderConfig -ErrorAction SilentlyContinue
    }
    if ([bool]::Parse($SuppressAdrenalin)) {
        $cn = 'HKLM:\SOFTWARE\AMD\CN'
        $paths = @($cn)
        if (-not [string]::IsNullOrWhiteSpace([string]$classPath)) { $paths = @($classPath) + $paths }
        foreach ($path in $paths) {
            if (-not (Test-Path $path)) { New-Item -Path $path -Force | Out-Null }
            foreach ($name in $script:updateSuppressNames) {
                Set-ItemProperty -Path $path -Name $name -Type String -Value 'true'
            }
        }
    } else {
        $paths = @('HKLM:\SOFTWARE\AMD\CN')
        if (-not [string]::IsNullOrWhiteSpace([string]$classPath)) { $paths = @($classPath) + $paths }
        foreach ($path in $paths) {
            foreach ($name in $script:updateSuppressNames) {
                Remove-ItemProperty -Path $path -Name $name -ErrorAction SilentlyContinue
            }
        }
    }
}

function Assert-ActiveRuntimeFiles($Gpu) {
    if ($null -eq $profile.runtimeFileAssertions -or @($profile.runtimeFileAssertions).Count -eq 0) { return }

    $service = [string](Get-CurrentDriverService $Gpu)
    if ([string]::IsNullOrWhiteSpace($service)) { throw 'The active display driver service could not be resolved.' }
    $imagePath = [string](Get-ItemPropertyValue "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name ImagePath)
    $kernelPath = $imagePath -replace '^\\SystemRoot', $env:windir
    if (-not (Test-Path -LiteralPath $kernelPath)) { throw "The active display kernel is missing: $kernelPath" }
    $driverStoreRoot = Split-Path -Parent (Split-Path -Parent $kernelPath)

    foreach ($assertion in $profile.runtimeFileAssertions) {
        $file = Resolve-SafeChild $driverStoreRoot ([string]$assertion.path)
        if (-not (Test-Path -LiteralPath $file)) { throw "Expected active runtime file is missing: $file" }
        $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
        if ($actual -ne [string]$assertion.sha256) {
            throw "Active runtime file hash mismatch for $($assertion.path). Expected=$($assertion.sha256) Actual=$actual"
        }
        Write-Line "RUNTIME_FILE_OK=$($assertion.path)=$actual"
    }
}

# --- Registry values this tool changes in the display class key -------------
# A blanket `reg import` of the exported class key used to be the rollback. It
# also overwrote values Windows itself maintains (InfPath, DriverVersion...) with
# stale ones, and wrote into whatever device owned that instance number at
# restore time. Only the values this tool touches are tracked and restored.

function Get-TrackedRegistryNames($SourceProfile) {
    $items = @()
    foreach ($setting in @($SourceProfile.registrySettings)) {
        if ([string]$setting.root -eq 'DisplayClass') {
            $items += [pscustomobject]@{ SubKey = [string]$setting.subKey; Name = [string]$setting.name }
        }
    }
    foreach ($name in $script:updateSuppressNames) {
        $items += [pscustomobject]@{ SubKey = ''; Name = $name }
    }
    return $items
}

function Resolve-ClassSubPath([string]$SubKey) {
    if ([string]::IsNullOrWhiteSpace($SubKey)) { return $script:classPath }
    return (Join-Path $script:classPath $SubKey)
}

function Save-RegistrySnapshot([string]$Folder) {
    if ([string]::IsNullOrWhiteSpace([string]$script:classPath)) { return }
    $entries = @()
    foreach ($item in (Get-TrackedRegistryNames $profile)) {
        $entry = [ordered]@{ SubKey = $item.SubKey; Name = $item.Name; Exists = $false; Kind = ''; Value = $null }
        $key = Get-Item -LiteralPath (Resolve-ClassSubPath $item.SubKey) -ErrorAction SilentlyContinue
        if ($key -and ($key.GetValueNames() -contains $item.Name)) {
            $kind = [string]$key.GetValueKind($item.Name)
            $raw = $key.GetValue($item.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            $entry.Exists = $true
            $entry.Kind = $kind
            if ($kind -eq 'Binary') { $entry.Value = [Convert]::ToBase64String([byte[]]$raw) }
            elseif ($kind -eq 'MultiString') { $entry.Value = @($raw) }
            else { $entry.Value = $raw }
        }
        $entries += [pscustomobject]$entry
    }
    $snapshot = [ordered]@{
        ClassKey = $script:classNative
        ProfileId = [string]$profile.id
        Entries = $entries
    }
    [IO.File]::WriteAllText((Join-Path $Folder 'registry-snapshot.json'), ($snapshot | ConvertTo-Json -Depth 6), $utf8NoBom)
    Write-Line "REGISTRY_SNAPSHOT=$($entries.Count) values"
}

# Minimal reader for backups made before registry-snapshot.json existed:
# returns "<subkey>|<name>" (lower case) -> @{ Kind; Value } for REG_DWORD and
# REG_SZ values, relative to the first key in the export.
function Read-RegFileValues([string]$RegPath) {
    $map = @{}
    $text = [IO.File]::ReadAllText($RegPath)
    $rootKey = $null
    $sub = $null
    foreach ($line in ($text -split "`r?`n")) {
        if ($line -match '^\[(.+)\]\s*$') {
            $keyPath = $Matches[1]
            if ($null -eq $rootKey) { $rootKey = $keyPath }
            if ($keyPath.StartsWith($rootKey, [StringComparison]::OrdinalIgnoreCase)) {
                $sub = $keyPath.Substring($rootKey.Length).TrimStart('\')
            } else {
                $sub = $null
            }
            continue
        }
        if ($null -eq $sub) { continue }
        if ($line -match '^"((?:[^"\\]|\\.)*)"=dword:([0-9a-fA-F]{8})\s*$') {
            $name = $Matches[1] -replace '\\(.)', '$1'
            $value = [BitConverter]::ToInt32([BitConverter]::GetBytes([Convert]::ToUInt32($Matches[2], 16)), 0)
            $map[($sub + '|' + $name).ToLowerInvariant()] = @{ Kind = 'DWord'; Value = $value }
        }
        elseif ($line -match '^"((?:[^"\\]|\\.)*)"="((?:[^"\\]|\\.)*)"\s*$') {
            $name = $Matches[1] -replace '\\(.)', '$1'
            $value = $Matches[2] -replace '\\(.)', '$1'
            $map[($sub + '|' + $name).ToLowerInvariant()] = @{ Kind = 'String'; Value = $value }
        }
    }
    return $map
}

function Get-BackupRegistryEntries([string]$Folder) {
    $snapshotPath = Join-Path $Folder 'registry-snapshot.json'
    if (Test-Path -LiteralPath $snapshotPath) {
        $snapshot = Get-Content -LiteralPath $snapshotPath -Raw -Encoding UTF8 | ConvertFrom-Json
        Write-Line 'REGISTRY_RESTORE_SOURCE=registry-snapshot.json'
        return @($snapshot.Entries)
    }

    $sourceProfile = $profile
    $backupProfilePath = Join-Path $Folder 'profile.json'
    if (Test-Path -LiteralPath $backupProfilePath) {
        try { $sourceProfile = Get-Content -LiteralPath $backupProfilePath -Raw -Encoding UTF8 | ConvertFrom-Json } catch {}
    }
    $regPath = Join-Path $Folder 'display-class.reg'
    $known = @{}
    if (Test-Path -LiteralPath $regPath) {
        try { $known = Read-RegFileValues $regPath } catch { Write-Line "REGISTRY_RESTORE_WARNING=$($_.Exception.Message)" }
    }
    Write-Line 'REGISTRY_RESTORE_SOURCE=display-class.reg (legacy backup, tracked values only)'
    $entries = @()
    foreach ($item in (Get-TrackedRegistryNames $sourceProfile)) {
        $lookup = ($item.SubKey + '|' + $item.Name).ToLowerInvariant()
        if ($known.ContainsKey($lookup)) {
            $entries += [pscustomobject]@{ SubKey = $item.SubKey; Name = $item.Name; Exists = $true; Kind = $known[$lookup].Kind; Value = $known[$lookup].Value }
        } else {
            $entries += [pscustomobject]@{ SubKey = $item.SubKey; Name = $item.Name; Exists = $false; Kind = ''; Value = $null }
        }
    }
    return $entries
}

function Restore-TrackedRegistry([string]$Folder) {
    $restored = 0
    $removed = 0
    foreach ($entry in (Get-BackupRegistryEntries $Folder)) {
        $path = Resolve-ClassSubPath ([string]$entry.SubKey)
        $name = [string]$entry.Name
        if ([bool]$entry.Exists) {
            if (-not (Test-Path -LiteralPath $path)) { New-Item -Path $path -Force | Out-Null }
            $kind = [string]$entry.Kind
            $value = switch ($kind) {
                'DWord' { [int]$entry.Value }
                'QWord' { [long]$entry.Value }
                'Binary' { ,[Convert]::FromBase64String([string]$entry.Value) }
                'MultiString' { ,[string[]]@($entry.Value) }
                default { [string]$entry.Value }
            }
            if ($kind -notin @('DWord', 'QWord', 'Binary', 'MultiString', 'ExpandString')) { $kind = 'String' }
            New-ItemProperty -LiteralPath $path -Name $name -PropertyType $kind -Value $value -Force | Out-Null
            $restored++
        }
        elseif (Test-Path -LiteralPath $path) {
            if ((Get-Item -LiteralPath $path).GetValueNames() -contains $name) {
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction SilentlyContinue
                $removed++
            }
        }
    }
    Write-Line "REGISTRY_RESTORE=Restored:$restored Removed:$removed"
}

function Find-BackupInf([string]$Folder) {
    $deviceToken = if ($hardwareId -match 'DEV_[0-9A-Fa-f]{4}') { $Matches[0] } else { 'DEV_' }
    $inf = Get-ChildItem -LiteralPath $Folder -Filter '*.inf' -File -Recurse |
        Where-Object { Select-String -LiteralPath $_.FullName -Pattern $deviceToken -SimpleMatch -Quiet } |
        Select-Object -First 1
    if (-not $inf) { throw "No display driver INF for $deviceToken was found in the backup: $Folder" }
    return $inf
}

function Restore-ExportedDisplayDriver([string]$Folder) {
    $restoreInf = Find-BackupInf $Folder
    Write-Line "RESTORE_INF=$($restoreInf.FullName)"

    $restoreGpu = Require-Gpu
    $activeInf = ([string](Get-CurrentInf $restoreGpu)).ToLowerInvariant()

    # The backup goes into the driver store before the current driver is removed,
    # so Windows moves the device straight to it (see the Install action).
    Write-Step 'restore-stage'
    $restoreName = Add-DriverPackage $restoreInf.FullName 'Backup driver staging'
    Write-Line "DRIVER_STAGED=$restoreName"

    Write-Step 'restore-install'
    if ($activeInf -notmatch '^oem\d+\.inf$') {
        Write-Line "DRIVER_REMOVE=SkippedInboxDriver:$activeInf"
    } elseif ($activeInf -eq $restoreName) {
        Write-Line "DRIVER_REMOVE=SkippedSamePackage:$activeInf"
    } else {
        Write-Line "DRIVER_REMOVE=$activeInf"
        $null = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/delete-driver', $activeInf, '/uninstall', '/force') `
            -SuccessCodes @(0, 3010) -Operation 'Current driver removal'
    }
    $null = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/add-driver', $restoreInf.FullName, '/install') `
        -SuccessCodes $script:pnputilDone -Operation 'Backup driver installation'

    Write-Step 'restore-registry'
    $restoreGpu = $null
    for ($attempt = 0; $attempt -lt 20 -and -not $restoreGpu; $attempt++) {
        Start-Sleep -Seconds 1
        $restoreGpu = Get-Gpu
    }
    if ($restoreGpu -and (Try-InitializeDisplayClassPaths $restoreGpu)) {
        Restore-TrackedRegistry $Folder
    } else {
        Write-Line 'REGISTRY_RESTORE=Skipped:display class key not available'
    }
    if ($restoreGpu) {
        Write-Line "ACTIVE_DRIVER_VERSION=$([string](Get-CurrentDriverVersion $restoreGpu))"
        Write-Line "PROBLEM_CODE=$(Get-ProblemCode $restoreGpu)"
    }
    Write-Line "ROLLBACK=Restored:$Folder"
}

if ($Action -eq 'Status') {
    $gpu = Get-Gpu
    $secureBoot = Test-SecureBoot
    $testSigning = $false
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $bcd = (& bcdedit.exe /enum '{current}' 2>$null | Out-String) } catch { $bcd = '' }
    $ErrorActionPreference = $previousPreference
    $prefix = 'testsigning'
    $reader = New-Object IO.StringReader([string]$bcd)
    while (($line = $reader.ReadLine()) -ne $null) {
        $trimmed = $line.Trim()
        if ($trimmed.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            $value = $trimmed.Substring($prefix.Length).Trim()
            $testSigning = $value -in @('Yes', 'On', 'True', '1')
            break
        }
    }
    $driverDate = ''
    $driverProvider = ''
    $rebootRequired = $false
    if ($gpu) {
        $rawDate = Get-DeviceProperty $gpu 'DEVPKEY_Device_DriverDate'
        if ($rawDate) { try { $driverDate = ([datetime]$rawDate).ToUniversalTime().ToString('yyyy-MM-dd') } catch {} }
        $driverProvider = [string](Get-DeviceProperty $gpu 'DEVPKEY_Device_DriverProvider')
        $rebootRequired = [bool](Get-DeviceProperty $gpu 'DEVPKEY_Device_IsRebootRequired')
    }
    [ordered]@{
        HardwarePresent = [bool]$gpu
        GpuName = if ($gpu) { [string]$gpu.Name } else { '' }
        HardwareId = if ($gpu) { [string]$gpu.PNPDeviceID } else { '' }
        ProblemCode = if ($gpu) { [uint32](Get-ProblemCode $gpu) } else { 0 }
        ProblemStatus = if ($gpu) { [string](Get-ProblemStatusText $gpu) } else { '' }
        SecureBootEnabled = $secureBoot
        TestSigningConfigured = $testSigning
        TestSigningActive = [bool](Test-CurrentBootTestSigning)
        CertificateImported = [bool](Test-LocalCertificateTrusted ([string]$profile.certificateSubject))
        DriverVersion = if ($gpu) { [string](Get-CurrentDriverVersion $gpu) } else { '' }
        DriverInf = if ($gpu) { [string](Get-CurrentInf $gpu) } else { '' }
        DriverDate = $driverDate
        DriverProvider = $driverProvider
        DeviceRebootRequired = $rebootRequired
    } | ConvertTo-Json -Compress
    exit 0
}

if ($Action -eq 'EnableTestSigning') {
    Require-Gpu | Out-Null
    Enable-TestSigning
    Write-Line 'TESTSIGNING=EnabledForNextBoot'
    exit 0
}

if ($Action -eq 'DisableTestSigning') {
    Require-Gpu | Out-Null
    Disable-TestSigning
    Write-Line 'TESTSIGNING=DisabledForNextBoot'
    exit 0
}

if ($Action -eq 'ConfigureDefaults') {
    $gpu = Require-Gpu
    Try-InitializeDisplayClassPaths $gpu | Out-Null
    Set-UpdateBlocks
    Write-Line 'DEFAULTS=Configured'
    exit 0
}

if ($Action -eq 'RemoveCertificate') {
    $subject = [string]$profile.certificateSubject
    if ([string]::IsNullOrWhiteSpace($subject)) { throw 'The selected profile does not define a local certificate subject.' }
    $gpu = Get-Gpu
    if ($gpu -and ([string](Get-CurrentDriverVersion $gpu) -eq [string]$profile.driverVersion)) {
        throw 'The locally signed driver is still installed. Restore a backup driver first, then remove the certificate.'
    }
    $removed = 0
    foreach ($store in 'TrustedPublisher', 'Root', 'My') {
        $found = @(Get-ChildItem "Cert:\LocalMachine\$store" -ErrorAction SilentlyContinue | Where-Object { $_.Subject -eq $subject })
        foreach ($certificate in $found) {
            if ($store -eq 'My') { Remove-Item -LiteralPath $certificate.PSPath -DeleteKey -Force }
            else { Remove-Item -LiteralPath $certificate.PSPath -Force }
            $removed++
            Write-Line "CERTIFICATE_REMOVED=$store/$($certificate.Thumbprint)"
        }
    }
    Write-Line "CERTIFICATES_REMOVED=$removed"
    exit 0
}

if ($Action -eq 'Install') {
    Write-Step 'validate'
    if (-not (Test-Path -LiteralPath $PackageRoot)) { throw "Prepared package not found: $PackageRoot" }
    Write-Line "INSTALL_PROFILE=$($profile.id)"
    Write-Line "PACKAGE_ROOT=$PackageRoot"
    $gpu = Require-Gpu
    Write-Line "GPU=$($gpu.Name)"
    Write-Line "CURRENT_DRIVER=$([string](Get-CurrentDriverVersion $gpu)) ($([string](Get-CurrentInf $gpu)))"
    Try-InitializeDisplayClassPaths $gpu | Out-Null
    $kernelModified = if ($null -ne $profile.kernelDriverModified) { [bool]$profile.kernelDriverModified } else { $true }
    $catalog = Resolve-SafeChild $PackageRoot ([string]$profile.catalogFile)
    $usesMicrosoftCatalog = Test-MicrosoftWhcpCatalog $catalog

    if ($kernelModified) {
        Enable-TestSigning
        Write-Line 'TESTSIGNING=EnabledForNextBoot'
        if (-not (Test-CurrentBootTestSigning)) {
            throw 'Test-signing is configured but is not active in the current Windows session. Restart Windows, then run installation.'
        }
    } elseif ($usesMicrosoftCatalog) {
        Write-Line 'TESTSIGNING=NotRequired'
        Write-Line 'CATALOG_TRUST=Microsoft_WHCP'
    } else {
        $certSubject = [string]$profile.certificateSubject
        if (-not (Test-LocalCertificateTrusted $certSubject)) {
            throw "Local signing certificate '$certSubject' is not present in Root and TrustedPublisher stores. Run Prepare first to import it."
        }
        Write-Line 'TESTSIGNING=NotRequired'
    }
    $kernel = Resolve-SafeChild $PackageRoot ([string]$profile.kernelDriverPath)
    Write-Line 'SIGNATURE_CHECK=Started'
    $catSig = Get-AuthenticodeSignature -LiteralPath $catalog
    if ($usesMicrosoftCatalog) {
        if ($catSig.Status -ne 'Valid' -or $catSig.SignerCertificate.Subject -notlike 'CN=Microsoft Windows Hardware Compatibility Publisher*') {
            throw "Microsoft catalog signature validation failed: $catalog"
        }
    } elseif ($catSig.Status -ne 'Valid' -or $catSig.SignerCertificate.Subject -ne [string]$profile.certificateSubject) {
        throw "Catalog signature validation failed: $catalog"
    }
    Write-Line "SIGNATURE_OK=$catalog"
    $kernelSig = Get-AuthenticodeSignature -LiteralPath $kernel
    if ($kernelModified) {
        if ($kernelSig.Status -ne 'Valid' -or $kernelSig.SignerCertificate.Subject -ne [string]$profile.certificateSubject) {
            throw "Kernel signature validation failed: $kernel"
        }
    } elseif ($kernelSig.Status -ne 'Valid') {
        throw "Original kernel driver signature is invalid: $kernel"
    }
    Write-Line "SIGNATURE_OK=$kernel"

    Write-Step 'backup'
    $currentInf = [string](Get-CurrentInf $gpu)
    $currentIsOem = $currentInf -match '^oem\d+\.inf$'
    $backup = $null
    if ($currentIsOem) {
        $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
        $backup = Join-Path $env:ProgramData "AMD BootCamp Driver Studio\Backups\$stamp"
        New-Item -ItemType Directory -Path $backup -Force | Out-Null
        Write-Line "BACKUP_FOLDER=$backup"
        Write-Line "DRIVER_EXPORT=$currentInf"
        $null = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/export-driver', $currentInf, $backup) -Operation 'Driver backup'
        Copy-Item -LiteralPath $ProfilePath -Destination (Join-Path $backup 'profile.json') -Force
        Save-RegistrySnapshot $backup
        if (-not [string]::IsNullOrWhiteSpace([string]$classNative)) {
            # Kept for reference only. Restores use registry-snapshot.json.
            try {
                $null = Invoke-Native -FilePath 'reg.exe' -Arguments @('export', $classNative, (Join-Path $backup 'display-class.reg'), '/y') -Operation 'Registry export'
            } catch {
                Write-Line "REGISTRY_EXPORT=Skipped:$($_.Exception.Message)"
            }
        }
    } else {
        Write-Line "BACKUP=SkippedNoPreviousOemDriver:$currentInf"
    }

    $swapStarted = $false          # from here on the device may no longer run its previous driver
    $newDriverBound = $false
    $registryPrepared = $false
    $previousRemoved = $false
    $stagedName = ''
    $stagedFingerprint = ''
    $currentInf = $currentInf.ToLowerInvariant()
    $previousFingerprint = if ($currentIsOem) { Get-InfFingerprint $currentInf } else { '' }
    try {
        $inf = Resolve-SafeChild $PackageRoot ([string]$profile.infName)
        $expectedVersion = [string]$profile.driverVersion

        # The new package is copied into the driver store BEFORE the current
        # driver is touched. On this hardware the inbox Basic Display driver
        # cannot take over once the AMD driver is gone (it fails to start with
        # 0xC00000E5), so removing the old driver first left nothing to draw the
        # screen for the whole copy and for everything after it. With the new
        # package already in the store, the device goes straight from the old
        # driver to the new one and the slow copy happens while the screen works.
        Write-Step 'stage'
        Write-Line "DRIVER_STAGE=$inf"
        $stagedName = Add-DriverPackage $inf 'Driver staging'
        $stagedFingerprint = Get-InfFingerprint $stagedName
        Write-Line "DRIVER_STAGED=$stagedName"

        # The driver reads its Boot Camp values when it starts, and the display
        # class key survives a driver change: write them before the swap so they
        # are already there for the very first start. They are written again
        # afterwards because the INF resets some of them.
        if ($backup -and -not [string]::IsNullOrWhiteSpace([string]$classPath)) {
            Apply-ProfileRegistry
            $registryPrepared = $true
            Write-Line 'PROFILE_REGISTRY=Prepared'
        }

        Write-Step 'install'
        Write-Line "DRIVER_INSTALL=$inf"
        $swapStarted = $true
        $null = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/add-driver', $inf, '/install') `
            -SuccessCodes $script:pnputilDone -Operation 'Driver installation'

        $bound = $false
        for ($attempt = 0; $attempt -lt 10; $attempt++) {
            $gpu = Get-Gpu
            $bound = Test-DriverBound $gpu $expectedVersion $stagedName
            if ($bound) { break }
            Start-Sleep -Seconds 1
        }
        if (-not $bound -and $currentIsOem -and $currentInf -ne $stagedName) {
            # Windows kept the previous driver because it ranks at least as high.
            # Removing that package makes the staged one the best match, and
            # Windows moves the device to it as part of the removal.
            Write-Line "DRIVER_REMOVE=$currentInf"
            $null = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/delete-driver', $currentInf, '/uninstall', '/force') `
                -SuccessCodes @(0, 3010) -Operation 'Previous driver removal'
            $previousRemoved = $true
            $null = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/add-driver', $inf, '/install') `
                -SuccessCodes $script:pnputilDone -Operation 'Driver installation'
        }

        Write-Step 'verify'
        for ($attempt = 0; $attempt -lt 60 -and -not $bound; $attempt++) {
            Start-Sleep -Seconds 1
            $gpu = Get-Gpu
            $bound = Test-DriverBound $gpu $expectedVersion $stagedName
        }
        if (-not $gpu) { throw "Supported GPU was not found after installation: $hardwareId" }
        $activeVersion = [string](Get-CurrentDriverVersion $gpu)
        $activeInf = ([string](Get-CurrentInf $gpu)).ToLowerInvariant()
        if (-not $bound) {
            throw "The newly installed driver did not become active. Expected $expectedVersion ($stagedName), active $activeVersion ($activeInf)"
        }
        $newDriverBound = $true
        Write-Line "ACTIVE_DRIVER_VERSION=$activeVersion"
        Write-Line "ACTIVE_DRIVER_INF=$activeInf"
        Initialize-DisplayClassPaths $gpu
        Assert-ActiveRuntimeFiles $gpu
        Write-Line 'RUNTIME_FILES=Verified'

        Write-Step 'registry'
        Apply-ProfileRegistry
        Write-Line 'PROFILE_REGISTRY=Applied'
        Set-UpdateBlocks
        Write-Line 'UPDATE_POLICIES=Applied'

        # A driver that fails after starting is flagged a moment later, so the
        # device is looked at more than once before it is called healthy.
        $problemCode = Get-ProblemCode $gpu
        for ($attempt = 0; $attempt -lt 4 -and $problemCode -eq 0; $attempt++) {
            Start-Sleep -Seconds 1
            $current = Get-Gpu
            if ($current) { $gpu = $current; $problemCode = Get-ProblemCode $gpu }
        }
        if ($script:fatalProblemCodes -contains [int]$problemCode) {
            throw "The newly installed driver reported Device Manager problem code $problemCode, which a restart cannot fix."
        }
        # Any other problem code (typically 43 right after a display driver swap)
        # clears when Windows restarts: the driver is kept, and because nothing
        # can draw the screen in that state the worker restarts Windows itself.

        # The previous package is no longer on the device. It is exported in the
        # backup folder; leaving a second AMD display package in the store would
        # only give Windows something to fall back to unasked. This comes after
        # the check above so that a rollback still finds the package in the store.
        if ($currentIsOem -and -not $previousRemoved -and $currentInf -ne $activeInf) {
            Write-Step 'remove'
            Remove-UnusedDriverPackage $currentInf $previousFingerprint 'PREVIOUS_DRIVER_PACKAGE'
        }

        Write-Step 'done'
        Write-Line "PROBLEM_CODE=$problemCode"
        if ($problemCode -ne 0) {
            Write-Line "PROBLEM_STATUS=$(Get-ProblemStatusText $gpu)"
            Write-Line 'RESULT=InstalledPendingRestart'
        } else {
            Write-Line 'RESULT=InstalledActive'
        }
        Write-Line 'REBOOT_REQUIRED=1'
        Write-Line "BACKUP=$(if ($backup) { $backup } else { 'NONE' })"
        exit 0
    }
    catch {
        $installError = $_.Exception
        Write-Line "INSTALL_ERROR=$(([string]$installError.Message) -replace '\s*[\r\n]+\s*', ' ')"
        if (-not $swapStarted) {
            # Nothing was done to the device yet: only tidy up.
            if ($registryPrepared) {
                try { Restore-TrackedRegistry $backup } catch { Write-Line "REGISTRY_RESTORE=Failed:$($_.Exception.Message)" }
            }
            if ($stagedName -ne $currentInf) {
                Remove-UnusedDriverPackage $stagedName $stagedFingerprint 'STAGED_DRIVER_PACKAGE'
            }
        }
        elseif ($backup) {
            try {
                Write-Step 'rollback'
                Write-Line "ROLLBACK=Started:$backup"
                Restore-ExportedDisplayDriver $backup
                Write-Line 'REBOOT_REQUIRED=1'
                # The new package must not stay behind in the store: it ranks as
                # high as the restored driver and is newer.
                $restoredInf = ([string](Get-CurrentInf (Require-Gpu))).ToLowerInvariant()
                if ($stagedName -ne $restoredInf -and $stagedName -ne $currentInf) {
                    Remove-UnusedDriverPackage $stagedName $stagedFingerprint 'STAGED_DRIVER_PACKAGE'
                }
            }
            catch {
                Write-Line "ROLLBACK=Failed:$($_.Exception.Message)"
            }
        }
        elseif ($newDriverBound) {
            # There was no previous OEM driver to go back to: remove the new one
            # so Windows falls back to its inbox display driver.
            try {
                Write-Step 'rollback'
                $failedInf = [string](Get-CurrentInf (Require-Gpu))
                if ($failedInf -match '^oem\d+\.inf$') {
                    $null = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/delete-driver', $failedInf, '/uninstall', '/force') `
                        -SuccessCodes @(0, 3010) -Operation 'New driver removal'
                    Write-Line "ROLLBACK=RemovedNewDriver:$failedInf"
                    Write-Line 'REBOOT_REQUIRED=1'
                }
            }
            catch {
                Write-Line "ROLLBACK=Failed:$($_.Exception.Message)"
            }
        }
        throw $installError
    }
}

if ($Action -eq 'Restore') {
    Write-Step 'validate'
    Require-Gpu | Out-Null
    if ([string]::IsNullOrWhiteSpace($BackupFolder) -or -not (Test-Path -LiteralPath $BackupFolder)) {
        throw "Backup folder not found: $BackupFolder"
    }
    Write-Line "BACKUP_FOLDER=$BackupFolder"
    Restore-ExportedDisplayDriver $BackupFolder
    Write-Step 'done'
    Write-Line 'RESULT=Restored'
    Write-Line 'REBOOT_REQUIRED=1'
    Write-Line 'RESTORE=Completed'
    exit 0
}
