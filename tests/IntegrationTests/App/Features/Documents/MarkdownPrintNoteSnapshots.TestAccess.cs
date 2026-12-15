// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;

namespace Notepads.Presentation.Controls.Print;

internal sealed partial class MarkdownPrintNoteSnapshots
{
    internal static Action<string> TestReleasingBaseline;

    static partial void OnReleasingBaseline(string path) => TestReleasingBaseline?.Invoke(path);
}
