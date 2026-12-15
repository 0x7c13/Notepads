// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;

namespace Notepads.Presentation.Controls.Dialog;

internal sealed partial class DialogQueue<TDialog, TResult> where TDialog : class
{
    internal Action<TDialog> TestCancellationRegistered;
    internal static Action<TDialog> TestAnyAdmission;
    partial void CancellationRegistered(TDialog dialog)
    {
        TestCancellationRegistered?.Invoke(dialog);
        TestAnyAdmission?.Invoke(dialog);
    }
}
