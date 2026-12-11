// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Notepads.Presentation.Helpers;

// Temporary operations own this private descendant gate exclusively. Public
// owner IsEnabled and its binding/local intent always belong to the caller.
internal sealed partial class ControlDisableState(Control owner, Control gate, Func<bool> isDisposed = null)
{
    private int _owners;
    private bool _retired;

    internal bool IsDisabled => _retired || _owners != 0;
    internal long Generation { get; private set; }

    internal IDisposable Acquire()
    {
        ObjectDisposedException.ThrowIf(_retired || isDisposed?.Invoke() == true, this);
        BeforeLeaseAllocation(owner);
        var lease = new Lease(this); // Allocation must precede any local input mutation.
        ++_owners; // Own before SetValue can deliver a reentrant callback.
        ++Generation;
        try
        {
            if (_owners == 1) gate.IsEnabled = false;
            // A dependency-property callback can retire the owner inside SetValue.
            ObjectDisposedException.ThrowIf(_retired || isDisposed?.Invoke() == true, this);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
        return lease;
    }

    static partial void BeforeLeaseAllocation(Control control);

    internal void Retire()
    {
        _retired = true;
        gate.IsEnabled = false;
    }

    private void Release()
    {
        if (--_owners != 0) return;
        if (_retired || isDisposed?.Invoke() == true) return;
        gate.ClearValue(Control.IsEnabledProperty);
    }

    private sealed partial class Lease(ControlDisableState owner) : IDisposable
    {
        private ControlDisableState _owner = owner;
        public void Dispose()
        {
            var current = _owner;
            _owner = null;
            current?.Release();
        }
    }
}
