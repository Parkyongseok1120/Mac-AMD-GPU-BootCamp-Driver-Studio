using System.Diagnostics;
using System.Text;
using AMD.BootCamp.WinUI.Models;

namespace AMD.BootCamp.WinUI.Services;

public sealed class PowerShellBridge
{
    private readonly AppLogger _log;
    private readonly string _powerShell = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

    public PowerShellBridge(AppLogger log) => _log = log;

    /// <summary>
    /// Runs a bundled script and returns everything it printed. Output is forwarded to the log
    /// line by line while the script is still running, so a long operation shows progress
    /// instead of one burst of text after it exits.
    /// </summary>
    /// <param name="logOutput">False for frequent read-only queries whose output is only data.</param>
    public async Task<ProcessResult> RunScriptAsync(
        string scriptName,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken = default,
        bool logOutput = true)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Scripts", scriptName);
        if (!File.Exists(script)) throw new FileNotFoundException("PowerShell bridge script is missing.", script);

        var start = new ProcessStartInfo
        {
            FileName = _powerShell,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        if (!process.Start()) throw new InvalidOperationException("Failed to start Windows PowerShell.");

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stdoutTask = PumpAsync(process.StandardOutput, stdout, logOutput ? _log.Info : null);
        var stderrTask = PumpAsync(process.StandardError, stderr, _log.Warning);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // A cancelled script must not keep running unseen in the background.
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _log.Warning($"The cancelled script could not be stopped: {ex.Message}");
            }
            throw;
        }
        return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static async Task PumpAsync(StreamReader reader, StringBuilder buffer, Action<string>? log)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            buffer.AppendLine(line);
            if (log is not null && !string.IsNullOrWhiteSpace(line)) log(line);
        }
    }

    public int StartDetachedScript(string scriptName, IEnumerable<string> arguments)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Scripts", scriptName);
        if (!File.Exists(script)) throw new FileNotFoundException("PowerShell worker script is missing.", script);

        var start = new ProcessStartInfo
        {
            FileName = _powerShell,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start the detached PowerShell worker.");
        _log.Info($"Detached worker started. PID={process.Id}");
        return process.Id;
    }

    public static void EnsureSuccess(ProcessResult result, string operation)
    {
        if (result.ExitCode == 0) return;
        var reason = DescribeFailure(result);
        throw new InvalidOperationException(reason.Length == 0
            ? $"{operation} failed with exit code {result.ExitCode}."
            : $"{operation} failed: {reason}");
    }

    /// <summary>
    /// The scripts report a failure as one "ERROR=..." line; anything else on stderr is a raw
    /// PowerShell error record, of which only the first line is the actual message.
    /// </summary>
    private static string DescribeFailure(ProcessResult result)
    {
        var marker = SplitLines(result.StandardOutput)
            .LastOrDefault(x => x.StartsWith("ERROR=", StringComparison.OrdinalIgnoreCase));
        if (marker is not null) return marker["ERROR=".Length..].Trim();

        var first = SplitLines(result.StandardError).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim() ?? string.Empty;
        return first.Length > 400 ? first[..400] + "..." : first;
    }

    private static string[] SplitLines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
}
