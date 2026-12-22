// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Notepads.Infrastructure.Diagnostics;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    // Logical ownership closes managed admission before a delayed XAML event.
    internal bool IsInputEnabled => !_disposed && IsEnabled && !_inputDisableState.IsDisabled && _view.IsEnabled;
    internal event EventHandler InputEnabledChanged;
    private bool _inputEnablementQueued;
    private long _inputDisableGeneration;
    private long? _coreIsEnabledCallback;
    private long? _viewIsEnabledCallback;

    private void HookInputEnablement()
    {
        _coreIsEnabledCallback = RegisterPropertyChangedCallback(Control.IsEnabledProperty, OnInputGatePropertyChanged);
        _viewIsEnabledCallback = _view.RegisterPropertyChangedCallback(Control.IsEnabledProperty, OnInputGatePropertyChanged);
        IsEnabledChanged += InputGateChanged;
        _view.IsEnabledChanged += InputGateChanged;
    }

    private void UnhookInputEnablement()
    {
        if (_coreIsEnabledCallback is long coreCallback)
        {
            _coreIsEnabledCallback = null;
            UnregisterPropertyChangedCallback(Control.IsEnabledProperty, coreCallback);
        }
        if (_viewIsEnabledCallback is long viewCallback)
        {
            _viewIsEnabledCallback = null;
            _view.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, viewCallback);
        }
        IsEnabledChanged -= InputGateChanged;
        _view.IsEnabledChanged -= InputGateChanged;
    }

    private void OnInputGatePropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (_disposed) return;
        // Advance at the effective disable transition before a later re-enable
        // can admit a fresh deferred paste; never run presentation work inline.
        if (sender is Control control && !control.IsEnabled)
        {
            _inputDisableGeneration++;
            _replacement?.Cancellation.Cancel();
        }
    }

    private async void InputGateChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (_disposed) return;
        // A stale deferred false notification after re-enable must not revoke a
        // newly admitted paste; keep counting only while input is still disabled.
        if (args.NewValue is false && !IsInputEnabled) _inputDisableGeneration++;
        if (_inputEnablementQueued) return;
        _inputEnablementQueued = true;
        var invoked = false;
        try
        {
            // Never run presentation or native reconciliation inline in a
            // lease's gate setter/finally. Read current state, not stale NewValue.
            await Dispatcher.TryRunAsync(CoreDispatcherPriority.Normal, () =>
            {
                invoked = true;
                _inputEnablementQueued = false;
                if (_disposed) return;
                try
                {
                    MarkdownEnabledChanged(this, null);
                    ReadingAids_EnabledChanged(this, null);
                }
                catch (Exception error) { LoggingService.LogException(error); }
                finally
                {
                    // Even a coalesced false/true round trip must replay a
                    // Loaded admission that waited behind the private gate.
                    try { InputEnabledChanged?.Invoke(this, EventArgs.Empty); }
                    catch (Exception error) { LoggingService.LogException(error); }
                }
            });
            if (!invoked) _inputEnablementQueued = false;
        }
        catch (Exception error)
        {
            if (!invoked) _inputEnablementQueued = false;
            if (!_disposed) LoggingService.LogException(error);
        }
    }
}
