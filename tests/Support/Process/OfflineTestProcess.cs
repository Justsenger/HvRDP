namespace HvRDP.Tests;

internal static class OfflineTestProcess
{
    // Set before the test platform is constructed. A delayed telemetry upload otherwise
    // initializes compression, sockets and TLS in the middle of process handle sampling.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Initialize() => Environment.SetEnvironmentVariable("TESTINGPLATFORM_TELEMETRY_OPTOUT", "1");
}
