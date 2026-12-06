using RideBound.Contracts.Serialization;
using RideBound.Runner.Configuration;
using RideBound.Runner.Protocol;

var executionMode = RunnerExecutionMode.OnlineRollingCost;
C1RunnerConfiguration? c1Configuration = null;

if (args.Length > 0)
{
    if (args is not (["--mode", "online" or "conformance"]
        or ["--mode", "online", "--c1-solver-config", _]
        or ["--mode", "online", "--c1-solver-config", _, "--commitment-config", _]))
    {
        await Console.Error.WriteLineAsync(
            "Usage: RideBound.Runner [--mode online|conformance] | " +
            "--mode online --c1-solver-config <path> [--commitment-config <path>]");
        return 64;
    }

    executionMode = args[1] == "conformance"
        ? RunnerExecutionMode.StructuralConformance
        : RunnerExecutionMode.OnlineRollingCost;

    if (args.Length >= 4)
    {
        try
        {
            var contents = await File.ReadAllBytesAsync(args[3]);
            if (args.Length == 6)
            {
                var commitment = await File.ReadAllBytesAsync(args[5]);
                c1Configuration = C1RunnerConfiguration.DecodeSeparated(commitment, contents);
            }
            else
            {
                c1Configuration = C1RunnerConfiguration.Decode(contents);
            }
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException or InvalidDataException
                or CanonicalJsonException or ArgumentException)
        {
            await Console.Error.WriteLineAsync($"Invalid C1 solver configuration: {error.Message}");
            return 64;
        }
    }
}

return await RunnerHost.RunAsync(
    Console.OpenStandardInput(),
    Console.OpenStandardOutput(),
    Console.Error,
    executionMode: executionMode,
    c1Configuration: c1Configuration);
