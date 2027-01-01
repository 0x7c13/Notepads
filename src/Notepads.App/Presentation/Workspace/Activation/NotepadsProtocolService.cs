// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
using Windows.ApplicationModel;
using Windows.System;

namespace Notepads.Presentation.Workspace.Activation;

public enum NotepadsOperationProtocol
{
    Unrecognized,
    OpenNewInstance
}

public static class NotepadsProtocolService
{
    private const string NewInstanceProtocolStr = "newinstance";

    internal static string SchemeForPackage(string name) =>
        name == "Notepads.GitHub" ? "notepads-github" : "notepads";

    internal static string CurrentScheme => SchemeForPackage(Package.Current.Id.Name);

    public static NotepadsOperationProtocol GetOperationProtocol(Uri uri) => GetOperationProtocol(uri, CurrentScheme);

    internal static NotepadsOperationProtocol GetOperationProtocol(Uri uri, string scheme)
    {
        try
        {
            var uriStr = uri.ToString().Trim();

            var prefix = scheme + "://";
            if (!uriStr.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return NotepadsOperationProtocol.Unrecognized;
            }

            var operation = uriStr.AsSpan(prefix.Length);

            if (operation.EndsWith("/", StringComparison.Ordinal))
            {
                operation = operation[..^1];
            }

            if (operation.Equals(NewInstanceProtocolStr, StringComparison.OrdinalIgnoreCase))
            {
                return NotepadsOperationProtocol.OpenNewInstance;
            }
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(NotepadsProtocolService)}] Failed to parse protocol: {uri}, exception: {ex}");
            AnalyticsService.TrackEvent("NotepadsProtocolService_FailedToParseProtocol");
        }

        return NotepadsOperationProtocol.Unrecognized;
    }

    public static async Task<bool> LaunchProtocolAsync(NotepadsOperationProtocol operation)
    {
        try
        {
            if (operation == NotepadsOperationProtocol.Unrecognized)
            {
                return false;
            }
            else if (operation == NotepadsOperationProtocol.OpenNewInstance)
            {
                var uriToLaunch = new Uri($"{CurrentScheme}://{NewInstanceProtocolStr}");
                var launchOptions = new LauncherOptions { TargetApplicationPackageFamilyName = Package.Current.Id.FamilyName };
                return await Launcher.LaunchUriAsync(uriToLaunch, launchOptions);
            }
            else
            {
                return false;
            }
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(NotepadsProtocolService)}] Failed to execute protocol: {operation}, Exception: {ex}");
            AnalyticsService.TrackEvent("NotepadsProtocolService_FailedToExecuteProtocol");
            return false;
        }
    }
}
