using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace EdgeGateway.Tests.Support;

/// <summary>从测试子进程持续读取输出，只保留有限长度的尾部日志及首行信号。</summary>
internal sealed class BoundedProcessOutputCapture
{
    private readonly object _sync = new();
    private readonly StringBuilder _tail = new();
    private readonly StringBuilder _firstLine = new();
    private readonly int _maximumCharacters;
    private readonly int _maximumFirstLineCharacters;
    private readonly TaskCompletionSource<string?> _firstLineSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _firstLineCompleted;

    public BoundedProcessOutputCapture(
        StreamReader reader,
        int maximumCharacters = 4096,
        int maximumFirstLineCharacters = 2048)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFirstLineCharacters);
        _maximumCharacters = maximumCharacters;
        _maximumFirstLineCharacters = maximumFirstLineCharacters;
        Completion = PumpAsync(reader);
    }

    /// <summary>子进程输出的第一行；管道关闭前没有输出时返回 null。</summary>
    public Task<string?> FirstLine => _firstLineSource.Task;

    /// <summary>输出读取任务；等待它结束可确认标准流已排空。</summary>
    public Task Completion { get; }

    /// <summary>当前保留的有界日志尾部。</summary>
    public string Tail
    {
        get
        {
            lock (_sync)
                return _tail.ToString();
        }
    }

    private async Task PumpAsync(StreamReader reader)
    {
        var buffer = new char[1024];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0)
                    break;

                AppendTail(buffer.AsSpan(0, read));
                CaptureFirstLine(buffer.AsSpan(0, read));
            }

            if (!_firstLineCompleted)
            {
                _firstLineCompleted = true;
                _firstLineSource.TrySetResult(_firstLine.Length == 0 ? null : _firstLine.ToString());
            }
        }
        catch (Exception exception)
        {
            _firstLineSource.TrySetException(exception);
            throw;
        }
    }

    private void AppendTail(ReadOnlySpan<char> value)
    {
        lock (_sync)
        {
            if (value.Length >= _maximumCharacters)
            {
                _tail.Clear();
                _tail.Append(value[^_maximumCharacters..]);
                return;
            }

            var excess = _tail.Length + value.Length - _maximumCharacters;
            if (excess > 0)
                _tail.Remove(0, excess);
            _tail.Append(value);
        }
    }

    private void CaptureFirstLine(ReadOnlySpan<char> value)
    {
        if (_firstLineCompleted)
            return;

        foreach (var character in value)
        {
            if (character == '\n')
            {
                _firstLineCompleted = true;
                _firstLineSource.TrySetResult(_firstLine.ToString().TrimEnd('\r'));
                return;
            }

            if (_firstLine.Length < _maximumFirstLineCharacters)
                _firstLine.Append(character);
        }
    }
}

/// <summary>按当前测试运行时解析 dotnet，并用参数数组启动指定程序集，兼容 Windows 与 Linux。</summary>
internal static class TestProcessHost
{
    public static ProcessStartInfo CreateDotnetAssemblyStartInfo(string assemblyPath, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(ResolveDotnetHost())
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(Path.GetFullPath(assemblyPath));
        return startInfo;
    }

    public static string ResolveDotnetHost()
    {
        var configuredHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(configuredHost) && File.Exists(configuredHost))
            return configuredHost;

        var currentHost = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(currentHost) &&
            File.Exists(currentHost) &&
            string.Equals(Path.GetFileNameWithoutExtension(currentHost), "dotnet", StringComparison.OrdinalIgnoreCase))
            return currentHost;

        var runtimeDirectory = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var dotnetRoot = runtimeDirectory.Parent?.Parent?.Parent?.FullName;
        var hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var rootHost = dotnetRoot is null ? null : Path.Combine(dotnetRoot, hostName);
        return rootHost is not null && File.Exists(rootHost) ? rootHost : hostName;
    }
}
