using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Services;

namespace TestControllerGrpc;

public partial class App
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int stdHandle);

    private const int AttachParentProcess = -1;
    private const int StdOutputHandle = -11;

    /// <summary>
    /// <c>--validate-all</c>: validate and exit before the single-instance check, so it can run beside a live controller.
    /// No window, no host, no agents.
    /// </summary>
    private static int RunValidateAllCli(string[] args)
    {
        // A WinExe has no console. Redirected output (Start-Process -RedirectStandardOutput) already has a handle.
        if (GetStdHandle(StdOutputHandle) == IntPtr.Zero && AttachConsole(AttachParentProcess))
        {
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            Console.WriteLine();
        }

        var output = Console.Out;
        if (!ValidateAllCli.TryParse(args, out var options, out _))
            return ValidateAllCli.Run(args, output); // prints the error and usage

        var configured = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .Build()[ParameterResolver.GlobalVariablesPathConfigKey];
        ParameterResolver.GlobalVariablesPath = ValidateAllCli.GlobalVariablesFileFor(options!, configured);

        try
        {
            return ValidateAllCli.Run(options!, output);
        }
        catch (Exception ex)
        {
            output.WriteLine($"Validate All failed to run: {ex.Message}");
            return ValidateAllCli.CouldNotValidate;
        }
        finally
        {
            output.Flush();
        }
    }
}
