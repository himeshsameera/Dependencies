using System;
using System.IO;
using System.Runtime.InteropServices;
using CliWrap;
using CliWrap.Buffered;
using CliWrap.Builders;
using Dependencies.ClrPh;
using NUnit.Framework;

[assembly: Parallelizable(ParallelScope.Children)]
[assembly: FixtureLifeCycle(LifeCycle.InstancePerTestCase)]

namespace Dependencies.Test;

[SetUpFixture]
public class TestEnvironment
{
    [OneTimeSetUp]
    public static void InitializeNativeLibrary()
    {
        // Native initialization changes process-wide state; finish it before any tests run.
        Assert.That(Phlib.InitializePhLib(), Is.True, "Could not initialize phlib.");
    }

    public static string TestDataPath(string fileName)
    {
        return Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", fileName);
    }

    public static string FrameworkDirectory(string framework) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", framework, "v4.0.30319");

    public static (int ExitCode, string StandardOutput, string StandardError) RunCli(params string[] arguments) =>
        RunCli(null, arguments);

    public static (int ExitCode, string StandardOutput, string StandardError) RunCli(
        Action<EnvironmentVariablesBuilder> environment, params string[] arguments)
    {
        // Tests set DOTNET_ROOT_* to a synthetic installation. Bypass apphost discovery
        // in those tests by using the same dotnet host as the test runtime.
        string directory = TestContext.CurrentContext.TestDirectory;
        var command = environment == null
            ? Cli.Wrap(Path.Combine(directory, "Dependencies.exe")).WithArguments(arguments)
            : Cli.Wrap(Path.GetFullPath(@"..\..\..\dotnet.exe", RuntimeEnvironment.GetRuntimeDirectory()))
                .WithArguments([Path.Combine(directory, "Dependencies.dll"), .. arguments])
                .WithEnvironmentVariables(environment);
        var result = command
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync()
            .GetAwaiter()
            .GetResult();
        return (result.ExitCode, result.StandardOutput, result.StandardError);
    }
}
