using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AMD.BootCamp.WinUI.Models;

namespace AMD.BootCamp.WinUI.Services;

public sealed partial class SystemOperationsService
{
    private readonly AppLogger _log;
    private readonly PowerShellBridge _bridge;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    public static string BackupRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AMD BootCamp Driver Studio", "Backups");
    public static string InstallResultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AMD BootCamp Driver Studio", "install-result.json");

    /// <summary>When Windows last started; used to tell whether a restart happened after an install.</summary>
    public static DateTimeOffset BootTime => DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public SystemOperationsService(AppLogger log, PowerShellBridge bridge)
    {
        _log = log;
        _bridge = bridge;
    }

    public async Task<SecurityStatus> GetStatusAsync(DriverProfile profile, CancellationToken cancellationToken = default)
    {
        var result = await _bridge.RunScriptAsync("System-Bridge.ps1",
        ["-Action", "Status", "-ProfilePath", profile.SourcePath], cancellationToken, logOutput: false);
        PowerShellBridge.EnsureSuccess(result, "System status query");
        var json = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(x => x.TrimStart().StartsWith('{'))
            ?? throw new InvalidDataException("System status query returned no data.");
        return JsonSerializer.Deserialize<SecurityStatus>(json, JsonOptions)
               ?? throw new InvalidDataException("System status JSON is invalid.");
    }

    public async Task EnableTestSigningAsync(DriverProfile profile, CancellationToken cancellationToken = default)
    {
        var result = await _bridge.RunScriptAsync("System-Bridge.ps1",
        ["-Action", "EnableTestSigning", "-ProfilePath", profile.SourcePath], cancellationToken);
        PowerShellBridge.EnsureSuccess(result, "Enable test-signing mode");
    }

    public async Task DisableTestSigningAsync(DriverProfile profile, CancellationToken cancellationToken = default)
    {
        var result = await _bridge.RunScriptAsync("System-Bridge.ps1",
        ["-Action", "DisableTestSigning", "-ProfilePath", profile.SourcePath], cancellationToken);
        PowerShellBridge.EnsureSuccess(result, "Disable test-signing mode");
    }

    public async Task ConfigureDefaultsAsync(
        DriverProfile profile,
        bool blockWindowsUpdate,
        bool suppressAdrenalin,
        CancellationToken cancellationToken = default)
    {
        var result = await _bridge.RunScriptAsync("System-Bridge.ps1",
        [
            "-Action", "ConfigureDefaults",
            "-ProfilePath", profile.SourcePath,
            "-BlockWindowsUpdate", blockWindowsUpdate ? "true" : "false",
            "-SuppressAdrenalin", suppressAdrenalin ? "true" : "false"
        ], cancellationToken);
        PowerShellBridge.EnsureSuccess(result, "Configure default driver policies");
    }

    /// <summary>Removes the locally generated signing certificate from the machine stores.</summary>
    public async Task<int> RemoveCertificateAsync(DriverProfile profile, CancellationToken cancellationToken = default)
    {
        var result = await _bridge.RunScriptAsync("System-Bridge.ps1",
        ["-Action", "RemoveCertificate", "-ProfilePath", profile.SourcePath], cancellationToken);
        PowerShellBridge.EnsureSuccess(result, "Local certificate removal");
        var line = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(x => x.StartsWith("CERTIFICATES_REMOVED=", StringComparison.OrdinalIgnoreCase));
        return line is not null && int.TryParse(line.Split('=', 2)[1], out var count) ? count : 0;
    }

    /// <summary>
    /// Starts the install in a separate process that outlives this app. The display driver is
    /// swapped while it runs, which the WinUI window does not survive; the worker shows its own
    /// progress window and reopens the app when it is done.
    /// </summary>
    /// <returns>The worker's process ID.</returns>
    public int StartDetachedInstall(
        DriverProfile profile,
        string preparedRoot,
        bool blockWindowsUpdate,
        bool suppressAdrenalin,
        string relaunchExecutable,
        string language)
    {
        return StartDetachedWorker(profile, relaunchExecutable, language,
        [
            "-Operation", "Install",
            "-PackageRoot", preparedRoot,
            "-BlockWindowsUpdate", blockWindowsUpdate ? "true" : "false",
            "-SuppressAdrenalin", suppressAdrenalin ? "true" : "false"
        ]);
    }

    /// <summary>Restores a backup through the same detached worker: it swaps the display driver too.</summary>
    /// <returns>The worker's process ID.</returns>
    public int StartDetachedRestore(
        DriverProfile profile,
        string backupFolder,
        string relaunchExecutable,
        string language)
    {
        if (!Directory.Exists(backupFolder))
            throw new DirectoryNotFoundException($"Backup folder not found: {backupFolder}");
        return StartDetachedWorker(profile, relaunchExecutable, language,
        [
            "-Operation", "Restore",
            "-BackupFolder", backupFolder
        ]);
    }

    /// <summary>
    /// Waits until the worker has put its progress window on screen (Windows PowerShell needs a
    /// few seconds to start), so the app does not disappear and leave the user with nothing to
    /// look at. The wait is short: the worker reaches the driver swap soon after.
    /// </summary>
    public static async Task WaitForWorkerWindowAsync(int processId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(processId);
                if (process.HasExited || process.MainWindowHandle != nint.Zero) return;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return; // The worker is gone or cannot be inspected: nothing to wait for.
            }
            await Task.Delay(150, cancellationToken);
        }
    }

    private int StartDetachedWorker(
        DriverProfile profile,
        string relaunchExecutable,
        string language,
        IEnumerable<string> operationArguments)
    {
        if (!File.Exists(relaunchExecutable))
            throw new FileNotFoundException("The application executable used for relaunch was not found.", relaunchExecutable);

        // A result left over from an earlier run must not be shown as the outcome of this one.
        ClearInstallResult();
        var arguments = new List<string>
        {
            "-ProfilePath", profile.SourcePath,
            "-ProfileId", profile.Id,
            "-RelaunchExecutable", relaunchExecutable,
            "-LogPath", _log.LogPath,
            "-Language", language
        };
        arguments.AddRange(operationArguments);
        return _bridge.StartDetachedScript("Install-Worker.ps1", arguments);
    }

    /// <summary>
    /// Loads the result the worker left behind. A file that cannot be read is set aside instead of
    /// failing start-up: it is written by a separate script and must never be able to block the app.
    /// </summary>
    public async Task<InstallResultSnapshot?> LoadInstallResultAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(InstallResultPath)) return null;
        try
        {
            await using var stream = File.OpenRead(InstallResultPath);
            return await JsonSerializer.DeserializeAsync<InstallResultSnapshot>(stream, JsonOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log.Warning($"The saved install result could not be read and was set aside: {ex.Message}");
            try
            {
                File.Move(InstallResultPath, InstallResultPath + ".invalid", overwrite: true);
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                _log.Warning($"The unreadable install result could not be moved: {moveError.Message}");
            }
            return null;
        }
    }

    public async Task SaveInstallResultAsync(InstallResultSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(InstallResultPath)!);
        await using var stream = new FileStream(InstallResultPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions, cancellationToken);
    }

    public void ClearInstallResult()
    {
        try
        {
            if (File.Exists(InstallResultPath)) File.Delete(InstallResultPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning($"The saved install result could not be removed: {ex.Message}");
        }
    }

    public IReadOnlyList<BackupEntry> ListBackups()
    {
        var root = BackupRoot;
        if (!Directory.Exists(root)) return [];
        var entries = new List<BackupEntry>();
        foreach (var folder in Directory.EnumerateDirectories(root).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var inf = Directory.EnumerateFiles(folder, "*.inf", SearchOption.AllDirectories).FirstOrDefault();
                if (inf is null) continue;
                var (driverDate, driverVersion) = ReadDriverVersion(inf);
                entries.Add(new BackupEntry
                {
                    Path = folder,
                    CreatedAt = ParseBackupTime(Path.GetFileName(folder)) ?? Directory.GetCreationTime(folder),
                    DriverVersion = driverVersion,
                    DriverDate = driverDate,
                    InfName = Path.GetFileName(inf)
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warning($"Backup folder skipped ({folder}): {ex.Message}");
            }
        }
        return entries;
    }

    private static DateTime? ParseBackupTime(string folderName) =>
        DateTime.TryParseExact(folderName, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value
            : null;

    /// <summary>Reads "DriverVer = MM/DD/YYYY, a.b.c.d" from the exported INF.</summary>
    private static (string Date, string Version) ReadDriverVersion(string infPath)
    {
        // File.ReadLines detects a UTF-16 byte-order mark, which exported INFs often carry.
        foreach (var line in File.ReadLines(infPath).Take(400))
        {
            var match = DriverVerPattern().Match(line);
            if (!match.Success) continue;
            var date = DateTime.TryParseExact(match.Groups[1].Value, "MM/dd/yyyy", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed)
                ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : match.Groups[1].Value;
            return (date, match.Groups[2].Value);
        }
        return (string.Empty, string.Empty);
    }

    [GeneratedRegex(@"^\s*DriverVer\s*=\s*(\d{2}/\d{2}/\d{4})\s*,\s*([0-9.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DriverVerPattern();

    public void RestartComputer()
    {
        _log.Warning("Restart requested by user.");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "shutdown.exe",
            Arguments = "/r /t 5 /c \"AMD Boot Camp Driver Studio restart\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }
}
