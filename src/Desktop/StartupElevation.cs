using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using XXB.Windows.Storage;

namespace XXB.Desktop;

internal static class StartupElevation
{
    private const int ErrorCancelled = 1223;
    private static readonly Lazy<bool> AdministratorStatus = new(IsCurrentProcessAdministrator);

    public static bool TryEnsure(IReadOnlyList<string> args, PortableStore store, out bool relaunchStarted)
    {
        relaunchStarted = false;
        if (args.Contains("--ui-preview") || IsAdministrator() || !IsEnabled(store))
            return true;

        try
        {
            StartElevated(args);
            relaunchStarted = true;
            return false;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == ErrorCancelled)
        {
            MessageBox.Show("未获得管理员权限，软件未启动。", "PP Auto Fish", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        catch (Exception error)
        {
            MessageBox.Show($"管理员启动失败：{error.Message}", "PP Auto Fish", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    public static bool TryRestartAsAdministrator(out string? error)
    {
        error = null;
        try
        {
            StartElevated(Environment.GetCommandLineArgs().Skip(1).ToArray());
            return true;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == ErrorCancelled)
        {
            return false;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static void StartElevated(IReadOnlyList<string> args)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定当前程序路径。");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in args)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start);
        if (process is null)
            throw new InvalidOperationException("无法启动管理员进程。");
    }

    private static bool IsEnabled(PortableStore store)
    {
        try
        {
            var settings = store.Read<JsonElement>("config/settings.json");
            if (settings.ValueKind != JsonValueKind.Object)
                return false;

            foreach (var property in settings.EnumerateObject())
            {
                if (string.Equals(property.Name, "RunAsAdministrator", StringComparison.OrdinalIgnoreCase))
                    return property.Value.ValueKind == JsonValueKind.True;
            }
        }
        catch
        {
            // The normal session reports configuration errors; startup elevation should not hide them.
        }

        return false;
    }

    internal static bool IsAdministrator() => AdministratorStatus.Value;

    private static bool IsCurrentProcessAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.IsAuthenticated &&
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
