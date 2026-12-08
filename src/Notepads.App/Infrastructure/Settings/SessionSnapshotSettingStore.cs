// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Notepads.Infrastructure.Settings;

internal readonly record struct SessionSnapshotSetting(bool Enabled, Guid Revision);

// A revision identifies an intent even when another process changes OFF -> ON ->
// OFF. All participating writers compare and publish under the same short gate.
internal sealed class SessionSnapshotSettingStore(string scopeIdentity, string valueKey, string revisionKey,
    Func<string, object> read, Action<string, object> write)
{
    private readonly string _gateName = "Notepads.SnapshotSetting." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scopeIdentity.ToUpperInvariant())));

    internal SessionSnapshotSetting Read() => UnderGate(ReadCore);

    internal SessionSnapshotSetting Write(bool enabled) => UnderGate(() => WriteCore(enabled));

    internal bool TryWrite(SessionSnapshotSetting expected, bool enabled, out SessionSnapshotSetting current)
    {
        var changed = false;
        current = UnderGate(() =>
        {
            var observed = ReadCore();
            if (observed != expected) return observed;
            changed = true;
            return WriteCore(enabled);
        });
        return changed;
    }

    private SessionSnapshotSetting ReadCore() => new(read(valueKey) is bool enabled ? enabled : true,
        read(revisionKey) is string text && Guid.TryParse(text, out var revision) ? revision : Guid.Empty);

    private SessionSnapshotSetting WriteCore(bool enabled)
    {
        var revision = Guid.NewGuid();
        // Retain the existing Boolean key. Publish the revision first: interruption
        // between these writes may refuse an old rollback, but cannot admit one.
        write(revisionKey, revision.ToString("N"));
        write(valueKey, enabled);
        return new(enabled, revision);
    }

    private T UnderGate<T>(Func<T> action)
    {
        using var gate = new Mutex(false, _gateName);
        try { gate.WaitOne(); }
        catch (AbandonedMutexException) { }
        try { return action(); }
        finally { gate.ReleaseMutex(); }
    }
}
