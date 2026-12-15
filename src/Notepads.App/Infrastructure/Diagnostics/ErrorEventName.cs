// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2025-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Globalization;

namespace Notepads.Infrastructure.Diagnostics;

internal static class ErrorEventName
{
    internal static string FromException(Exception exception)
    {
        if (exception == null) return "Error_Unknown_0x00000000";

        // Exception messages, stacks and Data can contain document text or paths.
        // Only stable diagnostic identifiers belong in an external event name.
        return $"Error_{exception.GetType().Name}_0x{exception.HResult.ToString("X8", CultureInfo.InvariantCulture)}";
    }
}
