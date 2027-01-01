using CliWrap;
using CliWrap.Buffered;

namespace ServiceLib.Manager;

public class CoreAdminManager
{
    private static readonly Lazy<CoreAdminManager> _instance = new(() => new());
    public static CoreAdminManager Instance => _instance.Value;
    private Config _config;
    private Func<bool, string, Task>? _updateFunc;
    private readonly object _sudoPidLock = new();
    private readonly HashSet<int> _linuxSudoPids = [];
    private const string _tag = "CoreAdminHandler";

    public async Task Init(Config config, Func<bool, string, Task> updateFunc)
    {
        if (_config != null)
        {
            return;
        }
        _config = config;
        _updateFunc = updateFunc;

        await Task.CompletedTask;
    }

    private async Task UpdateFunc(bool notify, string msg)
    {
        await (_updateFunc?.Invoke(notify, msg) ?? Task.CompletedTask);
    }

    private static string EscapeShellArg(string value)
    {
        return $"'{value.Replace("'", "'\\''")}'";
    }

    public async Task<ProcessService?> RunProcessAsLinuxSudo(string fileName, CoreInfo coreInfo, string configPath)
    {
        StringBuilder sb = new();
        sb.AppendLine("#!/bin/bash");
        var cmdLine = $"{EscapeShellArg(fileName)} {string.Format(coreInfo.Arguments, EscapeShellArg(Utils.GetBinConfigPath(configPath)))}";

        // Passing environment variables to the sudo command, here it only xray or sing-box.
        if (coreInfo.Environment.Count > 0)
        {
            var envArgs = string.Join(" ", coreInfo.Environment.Where(kv => kv.Value.IsNotEmpty()).Select(kv => $"{kv.Key}={EscapeShellArg(kv.Value!)}"));
            sb.AppendLine($"exec sudo -S -- env {envArgs} {cmdLine}");
        }
        else
        {
            sb.AppendLine($"exec sudo -S -- {cmdLine}");
        }

        var shFilePath = await FileUtils.CreateLinuxShellFile("run_as_sudo.sh", sb.ToString(), true);

        var procService = new ProcessService(
            fileName: shFilePath,
            arguments: "",
            workingDirectory: Utils.GetBinConfigPath(),
            displayLog: true,
            redirectInput: true,
            environmentVars: null,
            updateFunc: _updateFunc
        );

        await procService.StartAsync(AppManager.Instance.LinuxSudoPwd);

        if (procService is null or { HasExited: true })
        {
            procService?.Dispose();
            throw new Exception(ResUI.FailedToRunCore);
        }

        lock (_sudoPidLock)
        {
            _linuxSudoPids.Add(procService.Id);
        }

        return procService;
    }

    public async Task KillProcessAsLinuxSudo()
    {
        List<int> pids;
        lock (_sudoPidLock)
        {
            if (_linuxSudoPids.Count == 0)
            {
                return;
            }
            pids = [.. _linuxSudoPids];
            _linuxSudoPids.Clear();
        }

        try
        {
            var shellFileName = Utils.IsMacOS() ? Global.KillAsSudoOSXShellFileName : Global.KillAsSudoLinuxShellFileName;
            var shFilePath = await FileUtils.CreateLinuxShellFile("kill_as_sudo.sh", EmbedUtils.GetEmbedText(shellFileName), true);
            foreach (var pid in pids)
            {
                try
                {
                    var result = await Cli.Wrap("sudo")
                        .WithArguments(["-S", "--", shFilePath, pid.ToString()])
                        .WithStandardInputPipe(PipeSource.FromString(AppManager.Instance.LinuxSudoPwd))
                        .ExecuteBufferedAsync();

                    await UpdateFunc(false, result.StandardOutput.ToString());
                }
                catch (Exception ex)
                {
                    Logging.SaveLog(_tag, ex);
                }
            }

            await Task.Delay(1000); // Wait for a second to ensure the process is killed
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
    }
}
