using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RideBound.Contracts.Tests.Fixtures;
using RideBound.Runner.Protocol;

namespace RideBound.Runner.Tests.Protocol;

public sealed class RunnerEndToEndTests
{
    [Fact]
    public async Task Executable_process_keeps_diagnostics_off_stdout()
    {
        var assembly = typeof(RunnerHost).Assembly.Location;
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(assembly);
        startInfo.ArgumentList.Add("--mode");
        startInfo.ArgumentList.Add("conformance");
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        await process.StandardInput.WriteAsync(
            CompactFixture("hello/valid-hello.json"));
        await process.StandardInput.WriteLineAsync();
        await process.StandardInput.WriteLineAsync(
            """{"schemaVersion":"1.0.0","messageType":"shutdown","payload":{}}""");
        process.StandardInput.Close();
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.Equal(0, process.ExitCode);
        Assert.Equal(string.Empty, stderr);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.Equal("helloAck", ReadMessageType(lines[0]));
    }

    [Fact]
    public async Task Host_returns_nonzero_for_incomplete_eof_without_fake_response()
    {
        var input = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        var output = new MemoryStream();
        var diagnostics = new StringWriter();

        var exitCode = await RunnerHost.RunAsync(input, output, diagnostics);

        Assert.Equal(2, exitCode);
        Assert.Empty(output.ToArray());
        Assert.Contains("line-feed", diagnostics.ToString());
    }

    [Fact]
    public async Task Malformed_json_is_rejected_and_next_valid_message_still_runs()
    {
        var inputText = string.Join(
            '\n',
            "{not-json}",
            CompactFixture("hello/valid-hello.json"),
            """{"schemaVersion":"1.0.0","messageType":"shutdown","payload":{}}""") + '\n';

        var result = await RunInMemory(inputText);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("MALFORMED_JSON", result.StandardError);
        var lines = result.StandardOutput.Split(
            '\n',
            StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal("error", ReadMessageType(lines[0]));
        Assert.Equal("MALFORMED_JSON", ReadErrorCode(lines[0]));
        Assert.Equal("helloAck", ReadMessageType(lines[1]));
    }

    private static async Task<RunResult> RunInMemory(string transcript)
    {
        var input = new MemoryStream(Encoding.UTF8.GetBytes(transcript));
        var output = new MemoryStream();
        var diagnostics = new StringWriter();

        var exitCode = await RunnerHost.RunAsync(input, output, diagnostics);

        return new RunResult(
            exitCode,
            Encoding.UTF8.GetString(output.ToArray()),
            diagnostics.ToString());
    }

    private static string CompactFixture(string path) =>
        Compact(FixtureLoader.ReadUtf8(path));

    private static string Compact(string json) =>
        Encoding.UTF8.GetString(
            RideBound.Contracts.Serialization.CanonicalJson.Canonicalize(
                Encoding.UTF8.GetBytes(json)));

    private static string ReadMessageType(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.GetProperty("messageType").GetString()!;
    }

    private static string ReadErrorCode(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement
            .GetProperty("payload")
            .GetProperty("code")
            .GetString()!;
    }

    private sealed record RunResult(
        int ExitCode,
        string StandardOutput,
        string StandardError);
}
