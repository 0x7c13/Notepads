// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using Notepads.Infrastructure.Settings;

namespace NotepadsUnitTests;

public sealed class SessionSnapshotSettingStoreTests
{
    private const string ValueKey = "enabled";
    private const string RevisionKey = "revision";

    [Fact]
    public void LegacyBooleanAndMissingRevisionRemainReadableWithoutWrites()
    {
        var values = new Dictionary<string, object>();
        var store = Create(values, Guid.NewGuid().ToString());
        Assert.Equal(new SessionSnapshotSetting(true, Guid.Empty), store.Read());
        Assert.Empty(values);
        values[ValueKey] = false;
        Assert.Equal(new SessionSnapshotSetting(false, Guid.Empty), store.Read());
        Assert.Single(values);
    }

    [Fact]
    public void OlderOffCannotRollBackAnotherWritersOnOffIntent()
    {
        var values = new Dictionary<string, object>();
        var scope = Guid.NewGuid().ToString();
        var first = Create(values, scope);
        var second = Create(values, scope);
        var older = first.Write(false);
        second.Write(true);
        var latest = second.Write(false);
        Assert.NotEqual(older.Revision, latest.Revision);
        Assert.False(first.TryWrite(older, true, out var observed));
        Assert.Equal(latest, observed);
        Assert.Equal(latest, second.Read());
        Assert.IsType<bool>(values[ValueKey]);
        Assert.False((bool)values[ValueKey]);
    }

    [Fact]
    public async Task ComparingAndWritingShareTheGate()
    {
        var values = new Dictionary<string, object>();
        var scope = Guid.NewGuid().ToString();
        var original = Create(values, scope).Write(false);
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            Create(values, scope).TryWrite(original, true, out var current))));
        Assert.Single(results.Where(changed => changed));
        Assert.True(Create(values, scope).Read().Enabled);
    }

    [Fact]
    public void InterruptedValuePublicationStillInvalidatesAnOlderRollback()
    {
        var values = new Dictionary<string, object>();
        var scope = Guid.NewGuid().ToString();
        var store = Create(values, scope);
        var older = store.Write(false);
        var interrupted = new SessionSnapshotSettingStore(scope, ValueKey, RevisionKey,
            key => values.GetValueOrDefault(key), (key, value) =>
            {
                if (key == ValueKey) throw new IOException("Value publication was interrupted.");
                values[key] = value;
            });
        Assert.Throws<IOException>(() => interrupted.Write(true));
        Assert.False(store.TryWrite(older, true, out var current));
        Assert.False(current.Enabled);
        Assert.NotEqual(older.Revision, current.Revision);
    }

    private static SessionSnapshotSettingStore Create(Dictionary<string, object> values, string scope) =>
        new(scope, ValueKey, RevisionKey, key => values.GetValueOrDefault(key), (key, value) => values[key] = value);
}
