// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Notepads.Infrastructure.Diagnostics;

namespace Notepads.Presentation.Views.Settings;

internal sealed partial class SettingsPreferenceCommit
{
    internal bool IsRunning { get; private set; }

    internal bool Run(Action commit, Action synchronize)
    {
        if (IsRunning) return false;
        IsRunning = true;
        try { commit(); return true; }
        catch (Exception error) { LoggingService.LogException(error); return false; }
        finally
        {
            try { synchronize(); }
            catch (Exception error) { LoggingService.LogException(error); }
            finally { IsRunning = false; }
        }
    }
}
