// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Notepads.Composition;

// A handle, not mutex ownership, marks a dedicated receiver as unavailable to
// ordinary activations. Windows removes it even if the receiver terminates.
internal sealed partial class PendingWindowMove : IDisposable
{
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "Dispose atomically exchanges the owned mutex to null and disposes the returned instance.")]
    private Mutex _marker;

    internal PendingWindowMove(string familyName, Guid instanceId) =>
        _marker = new Mutex(false, Name(familyName, instanceId));

    internal static bool Exists(string familyName, string instanceKey)
    {
        if (!Guid.TryParse(instanceKey, out var instanceId)) return false;
        try
        {
            if (!Mutex.TryOpenExisting(Name(familyName, instanceId), out var marker)) return false;
            marker.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Inaccessible metadata cannot make an unready receiver routable.
            return true;
        }
    }

    private static string Name(string familyName, Guid instanceId) =>
        "Notepads.WindowMovePending." + familyName + "." + instanceId.ToString("N");

    public void Dispose() => Interlocked.Exchange(ref _marker, null)?.Dispose();
}
