// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

namespace Notepads.Presentation.Workspace;

internal sealed partial class SessionController
{
    internal bool TestHasSessionBackupTimer => _timer != null;
    internal WorkspaceTab[] TestPendingImports => _imports.ToArray();
}
