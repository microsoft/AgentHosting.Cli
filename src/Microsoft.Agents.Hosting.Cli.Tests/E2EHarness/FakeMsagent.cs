namespace Microsoft.Agents.Hosting.Cli.Tests.E2EHarness;

internal sealed class FakeMsagent
{
    private readonly string _directory;
    private readonly string _invocationLog;
    private readonly string _environmentLog;
    private readonly string _directoryLog;
    private readonly string _connectorLog;

    public FakeMsagent(string directory, string standardOutput)
        : this(directory, [(standardOutput, 0)])
    {
    }

    public FakeMsagent(string directory, IReadOnlyList<(string StandardOutput, int ExitCode)> responses)
    {
        Directory.CreateDirectory(directory);

        for (var index = 0; index < responses.Count; index++)
        {
            File.WriteAllText(Path.Combine(directory, $"stdout-{index + 1}.txt"), responses[index].StandardOutput);
            File.WriteAllText(Path.Combine(directory, $"exit-{index + 1}.txt"), $"{responses[index].ExitCode}");
        }

        File.WriteAllText(Path.Combine(directory, "last.txt"), $"{responses.Count}");
        File.WriteAllText(Path.Combine(directory, "count.txt"), "0");
        _directory = directory;
        _invocationLog = Path.Combine(directory, "invocations.log");
        _environmentLog = Path.Combine(directory, "environment.log");
        _directoryLog = Path.Combine(directory, "directories.log");
        _connectorLog = Path.Combine(directory, "connectors.log");
        ExecutablePath = Path.Combine(directory, OperatingSystem.IsWindows() ? "msagent.cmd" : "msagent");

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(ExecutablePath, "@echo off\r\nset /p count=<\"%~dp0count.txt\"\r\nset /a count=count+1\r\n>\"%~dp0count.txt\" echo %count%\r\nmore >\"%~dp0stdin-%count%.txt\"\r\n>>\"%~dp0invocations.log\" echo(%*\r\n>>\"%~dp0environment.log\" echo(%AH_CLI_FEATURES%^|%AH_CLI_AMS_ENDPOINT%^|%AH_CLI_AMSDP_ENDPOINT%\r\n>>\"%~dp0directories.log\" echo(%CD%\r\nset listing=\r\nfor /d %%d in (connectors\\*) do call set \"listing=%%listing%% %%~nxd\"\r\n>>\"%~dp0connectors.log\" echo(%listing%\r\nset response=%count%\r\nif not exist \"%~dp0stdout-%response%.txt\" set /p response=<\"%~dp0last.txt\"\r\ntype \"%~dp0stdout-%response%.txt\"\r\nset /p code=<\"%~dp0exit-%response%.txt\"\r\nexit /b %code%\r\n");
        }
        else
        {
            File.WriteAllText(ExecutablePath, "#!/bin/sh\ndirectory=\"$(dirname \"$0\")\"\ncount=$(($(cat \"$directory/count.txt\") + 1))\necho \"$count\" > \"$directory/count.txt\"\ncat > \"$directory/stdin-$count.txt\"\nprintf '%s\\n' \"$*\" >> \"$directory/invocations.log\"\nprintf '%s|%s|%s\\n' \"$AH_CLI_FEATURES\" \"$AH_CLI_AMS_ENDPOINT\" \"$AH_CLI_AMSDP_ENDPOINT\" >> \"$directory/environment.log\"\npwd >> \"$directory/directories.log\"\nprintf '%s\\n' \"$(ls connectors 2>/dev/null | tr '\\n' ' ')\" >> \"$directory/connectors.log\"\nresponse=$count\n[ -f \"$directory/stdout-$response.txt\" ] || response=$(cat \"$directory/last.txt\")\ncat \"$directory/stdout-$response.txt\"\nexit \"$(cat \"$directory/exit-$response.txt\")\"\n");
            File.SetUnixFileMode(ExecutablePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public string ExecutablePath { get; }

    public IReadOnlyList<string> Invocations => File.Exists(_invocationLog) ? File.ReadAllLines(_invocationLog) : [];

    public IReadOnlyList<string> Environments => File.Exists(_environmentLog) ? File.ReadAllLines(_environmentLog) : [];

    public IReadOnlyList<string> WorkingDirectories => File.Exists(_directoryLog) ? File.ReadAllLines(_directoryLog) : [];

    public IReadOnlyList<string> ConnectorFolders => File.Exists(_connectorLog) ? [.. File.ReadAllLines(_connectorLog).Select(line => line.Trim())] : [];

    public string StandardInput(int invocation) => File.ReadAllText(Path.Combine(_directory, $"stdin-{invocation}.txt")).Trim();
}
