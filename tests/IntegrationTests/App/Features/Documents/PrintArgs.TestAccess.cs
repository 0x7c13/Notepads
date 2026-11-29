// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace Notepads.Presentation.Controls.Print;

public static partial class PrintArgs
{
    internal static async Task TestRetirementWaitsAfterCancellationErrorAsync()
    {
        var pagination = new Pagination(default);
        using var registration = pagination.Cancellation.Token.Register(
            () => throw new InvalidOperationException("Injected print cancellation callback failure."));
        var retirement = RetirePaginationAsync(pagination);
        var completedEarly = retirement.IsCompleted;
        pagination.Completion.SetCanceled();
        await retirement;
        Check(!completedEarly, "Retirement must wait for pagination after a cancellation callback throws.");
    }
}
