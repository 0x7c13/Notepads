// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Notepads.Infrastructure.Diagnostics;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.Resources;

namespace Notepads.Presentation.Workspace;

internal static class ClipboardWriter
{
    internal static bool TryCopyText(string text)
    {
        var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        data.SetText(text);
        if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = true, IsRoamable = true }))
            return false;
        Clipboard.Flush();
        return true;
    }

    internal static void CopyFullPath(string path, ResourceLoader resources)
    {
        try
        {
            if (TryCopyText(path))
                NotificationCenter.Instance.PostNotification(resources.GetString("Clipboard_NotificationMsg_Copied"), 1500);
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(ClipboardWriter)}] Failed to copy full path: {ex.Message}");
        }
    }
}
