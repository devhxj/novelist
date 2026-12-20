using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

/// <summary>Runs one non-interactive CLI turn in a fresh directory with only this window's data.</summary>
public sealed class AgyChapterAgent : IExternalChapterAgent
{
    private const int OutputLimit = 256 * 1024;
    private readonly Func<string, string, ProcessStartInfo> _startInfo;

    public AgyChapterAgent() : this((directory, schema) =>
    {
        var info = CreateStartInfo(directory, schema);
        // Only search explicit absolute PATH entries. Never resolve an executable in a book's directory.
        var executable = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        info.FileName = paths.Select(path => path.Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(path => Path.Combine(path, executable)).FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("未在 PATH 中找到 agy，请检查安装。");
        return info;
    }) { }

    internal AgyChapterAgent(Func<string, string, ProcessStartInfo> startInfo) => _startInfo = startInfo;

    public async ValueTask<string> RunAsync(string prompt, string jsonSchema, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Directory.CreateTempSubdirectory("novelist-agy-");
        try
        {
            // Send a single escaped event through the pipe. Never place book data in argv or a file.
            var input = new JsonObject
            {
                ["event"] = "user",
                ["message"] = new JsonObject { ["content"] = prompt }
            }.ToJsonString();
            return await ExecuteAsync(_startInfo(directory.FullName, jsonSchema), input, cancellationToken);
        }
        finally
        {
            // The CLI's embedded language server may briefly hold its working directory open.
            for (var attempt = 0; ; attempt++)
            {
                try { directory.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 5) { await Task.Delay(100); }
            }
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string directory, string schema)
    {
        var info = new ProcessStartInfo("agy")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[]
        {
            "--sandbox", "--no-server", "--disable-slash-commands", "--mode", "plan",
            "--settings", """{"permissions":{"deny":["read_file(*)","write_file(*)","command(*)","read_url(*)","execute_url(*)","mcp(*)"]}}""",
            "--print-timeout", "120s", "--input-format", "stream-json", "--output-format", "stream-json", "--json-schema", schema
        })
            info.ArgumentList.Add(argument);
        return info;
    }

    private static async Task<string> ExecuteAsync(ProcessStartInfo info, string input, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(135));
        var token = timeout.Token;
        using var process = new Process { StartInfo = info };
        try
        {
            token.ThrowIfCancellationRequested();
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("无法启动 agy，请检查安装及 PATH 配置。");
        }

        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* Process exited between the check and Kill. */ }
            catch (Win32Exception ex)
            {
                Trace.TraceWarning("Failed to terminate agy process tree (native error {0}).", ex.NativeErrorCode);
            }
        });

        async Task<string> ReadBoundedAsync(StreamReader reader, bool diagnostic)
        {
            var buffer = new char[4096];
            var output = new StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer, token)) > 0)
            {
                output.Append(buffer, 0, count);
                if (output.Length > OutputLimit || (diagnostic && output.Length < 8192 &&
                    output.ToString().Contains("Authentication required", StringComparison.OrdinalIgnoreCase)))
                {
                    timeout.Cancel();
                    throw new InvalidOperationException(output.Length > OutputLimit
                        ? "agy 输出超出限制。" : "请先在终端登录 agy，再运行外部拆章。");
                }
            }
            return output.ToString();
        }

        async Task SendAsync()
        {
            try
            {
                await process.StandardInput.WriteLineAsync(input.AsMemory(), token);
                await process.StandardInput.FlushAsync(token);
            }
            finally
            {
                process.StandardInput.Close();
            }
        }

        try
        {
            var output = ReadBoundedAsync(process.StandardOutput, false);
            var error = ReadBoundedAsync(process.StandardError, true);
            await Task.WhenAll(output, error, SendAsync(), process.WaitForExitAsync(token));
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new InvalidOperationException($"agy 拆章失败，退出码 {process.ExitCode}。请检查登录与沙箱配置。");
            return ParseResult(await output);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is IOException or OperationCanceledException)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("agy 拆章超时。");
        }
        finally
        {
            if (!process.HasExited)
            {
                timeout.Cancel();
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanup.Token);
            }
        }
    }

    internal static string ParseResult(string output)
    {
        string? result = null;
        try
        {
            foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var evt = JsonElement.Parse(line);
                if (evt.ValueKind != JsonValueKind.Object || !evt.TryGetProperty("event", out var type) ||
                    type.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("agy 返回的事件格式无效。");
                if (type.ValueEquals("error"))
                    throw new InvalidOperationException("agy 报告拆章失败。");
                if (!type.ValueEquals("result")) continue;
                if (result is not null || !evt.TryGetProperty("result", out var payload) ||
                    payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("status", out var status) ||
                    status.ValueKind != JsonValueKind.String || !status.ValueEquals("SUCCESS") ||
                    !payload.TryGetProperty("structured_output", out var value) || value.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("agy 必须返回唯一的拆章结果。");
                result = value.GetRawText();
            }
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("agy 输出不是有效的 JSON 事件流。");
        }
        return result ?? throw new InvalidOperationException("agy 未返回拆章结果。");
    }
}
