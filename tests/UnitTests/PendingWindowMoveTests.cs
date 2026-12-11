// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using Notepads.Composition;

namespace NotepadsUnitTests;

public sealed class PendingWindowMoveTests
{
    [Fact]
    public async Task MarkerIsHandleLifetimeWithoutThreadOwnership()
    {
        var family = "Tests." + Guid.NewGuid().ToString("N");
        var instance = Guid.NewGuid();
        Assert.False(PendingWindowMove.Exists(family, instance.ToString()));
        var pending = new PendingWindowMove(family, instance);
        try
        {
            Assert.True(PendingWindowMove.Exists(family, instance.ToString("N")));
            Assert.True(await Task.Run(() => PendingWindowMove.Exists(family, instance.ToString())));
            Assert.False(PendingWindowMove.Exists(family, Guid.NewGuid().ToString()));
            Assert.False(PendingWindowMove.Exists(family, "legacy-non-guid"));
            // Handle disposal can occur on another thread: there is no owner to release.
            await Task.Run(pending.Dispose);
            Assert.False(PendingWindowMove.Exists(family, instance.ToString()));
        }
        finally { pending.Dispose(); }
    }
}
