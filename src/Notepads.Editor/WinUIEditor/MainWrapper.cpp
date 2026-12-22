// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include "pch.h"
#include "MainWrapper.h"
#include "EditorBaseControl.h"

namespace WinUIEditor
{
	MainWrapper::MainWrapper(winrt::DUXC::Control const &control) : Wrapper(control)
	{
	}

	void MainWrapper::SetMouseCapture(bool on)
	{
		if (!_mouseCaptureElement)
		{
			return;
		}

		if (on)
		{
			if (_lastPointer) // Todo: Check if works
			{
				_captured = _mouseCaptureElement.CapturePointer(_lastPointer);
			}
		}
		else
		{
			_mouseCaptureElement.ReleasePointerCaptures(); // Todo: Or just one?
			_captured = false;
		}
	}

	bool MainWrapper::HaveMouseCapture()
	{
		return _captured;
	}

	bool MainWrapper::IsEnabled() const noexcept
	{
		try
		{
			const auto control = _control.get();
			return control && control.IsEnabled();
		}
		catch (winrt::hresult_error const &)
		{
			return false;
		}
	}

	bool MainWrapper::IsDrawingVisible() const noexcept
	{
		try
		{
			const auto control = _control.get();
			const auto editor = control ? control.try_as<winrt::WinUIEditor::EditorBaseControl>() : nullptr;
			return editor && winrt::get_self<winrt::WinUIEditor::implementation::EditorBaseControl>(editor)->IsDrawingVisible();
		}
		catch (winrt::hresult_error const &)
		{
			return false;
		}
	}

	void MainWrapper::SetMouseCaptureElement(winrt::DUX::UIElement const &element)
	{
		ReleaseMouseCaptureElement();
		_mouseCaptureElement = element;
		if (!element) return;
		_pointerPressedRevoker = element.PointerPressed(winrt::auto_revoke, [weak = weak_from_this()](winrt::Windows::Foundation::IInspectable const &sender, winrt::DUX::Input::PointerRoutedEventArgs const &args)
			{
				if (const auto self = weak.lock(); self && sender == self->_mouseCaptureElement)
					self->_lastPointer = args.Pointer();
			});
		_pointerCaptureLostRevoker = element.PointerCaptureLost(winrt::auto_revoke, [weak = weak_from_this()](winrt::Windows::Foundation::IInspectable const &sender, winrt::DUX::Input::PointerRoutedEventArgs const &/*args*/)
			{
				if (const auto self = weak.lock(); self && sender == self->_mouseCaptureElement)
					self->_captured = false;
			});
	}

	void MainWrapper::ReleaseMouseCaptureElement(bool apartmentClosed) noexcept
	{
		const auto element = std::exchange(_mouseCaptureElement, nullptr);
		const bool captured = std::exchange(_captured, false);
		_lastPointer = nullptr;
		// These revokers hold weak references and remove at the noexcept ABI.
		_pointerPressedRevoker.revoke();
		_pointerCaptureLostRevoker.revoke();
		if (element && captured && !apartmentClosed)
		{
			try {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
				++_captureCleanupCalls;
				if (_captureCleanupFault) winrt::throw_hresult(RO_E_CLOSED);
#endif
				element.ReleasePointerCaptures();
			}
			catch (...) { /* References and event admission are already retired. */ }
		}
	}

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	bool MainWrapper::ProbeMouseCaptureCleanup(bool apartmentClosed)
	{
		const auto element = _mouseCaptureElement;
		if (!element || !_pointerPressedRevoker || !_pointerCaptureLostRevoker) return false;
		// No synthetic OS pointer is needed: fault at the release call itself.
		_captured = true;
		_captureCleanupFault = true;
		_captureCleanupCalls = 0;
		ReleaseMouseCaptureElement(apartmentClosed);
		const bool retired = !_mouseCaptureElement && !_lastPointer && !_captured &&
			!_pointerPressedRevoker && !_pointerCaptureLostRevoker && _captureCleanupCalls == (apartmentClosed ? 0 : 1);
		_captureCleanupFault = false;
		SetMouseCaptureElement(element);
		return retired;
	}
#endif

	void MainWrapper::SetCursor(winrt::DCUR cursor)
	{
		winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread().PointerCursor(winrt::Windows::UI::Core::CoreCursor{ cursor, 0 });
	}

	void MainWrapper::SetScrollBars(winrt::DUX::Controls::Primitives::ScrollBar const &horizontalScrollBar, winrt::DUX::Controls::Primitives::ScrollBar const &verticalScrollBar)
	{
		_horizontalScrollBar = horizontalScrollBar;
		_verticalScrollBar = verticalScrollBar;
	}

	bool MainWrapper::HasScrollBars()
	{
		return _horizontalScrollBar && _verticalScrollBar;
	}

	void MainWrapper::UpdateScrollBarLayout(int gutterPixels, bool rightToLeft)
	{
		if (_verticalScrollBar) {
			const int column = rightToLeft ? 0 : 2;
			if (winrt::DUXC::Grid::GetColumn(_verticalScrollBar) != column)
				winrt::DUXC::Grid::SetColumn(_verticalScrollBar, column);
		}
		if (!_horizontalScrollBar)
			return;
		const double inset{ gutterPixels * 96.0 / LogicalDpi() };
		const winrt::DUX::Thickness margin{ rightToLeft ? 0 : inset, 0, rightToLeft ? inset : 0, 0 };
		if (_horizontalScrollBar.Margin() != margin)
			_horizontalScrollBar.Margin(margin);
	}

	void MainWrapper::HorizontalScrollBarValue(double value)
	{
		_horizontalScrollBar.Value(value);
	}

	void MainWrapper::VerticalScrollBarValue(double value)
	{
		_verticalScrollBar.Value(value);
	}

	void MainWrapper::HorizontalScrollBarMinimum(double value)
	{
		_horizontalScrollBar.Minimum(value);
	}

	void MainWrapper::VerticalScrollBarMinimum(double value)
	{
		_verticalScrollBar.Minimum(value);
	}

	void MainWrapper::HorizontalScrollBarMaximum(double value)
	{
		_horizontalScrollBar.Maximum(value);
	}

	void MainWrapper::VerticalScrollBarMaximum(double value)
	{
		_verticalScrollBar.Maximum(value);
	}

	void MainWrapper::HorizontalScrollBarViewportSize(double value)
	{
		_horizontalScrollBar.ViewportSize(value);
	}

	void MainWrapper::VerticalScrollBarViewportSize(double value)
	{
		_verticalScrollBar.ViewportSize(value);
	}

	void MainWrapper::HorizontalScrollBarVisible(bool value)
	{
		_horizontalScrollBar.Visibility(value ? winrt::DUX::Visibility::Visible : winrt::DUX::Visibility::Collapsed);
	}

	std::pair<bool, bool> MainWrapper::ScrollBarVisibility() const
	{
		return {
			_horizontalScrollBar && _horizontalScrollBar.Visibility() == winrt::DUX::Visibility::Visible,
			_verticalScrollBar && _verticalScrollBar.Visibility() == winrt::DUX::Visibility::Visible
		};
	}

	void MainWrapper::VerticalScrollBarVisible(bool value)
	{
		_verticalScrollBar.Visibility(value ? winrt::DUX::Visibility::Visible : winrt::DUX::Visibility::Collapsed);
	}

	double MainWrapper::HorizontalScrollBarValue()
	{
		return _horizontalScrollBar.Value();
	}

	double MainWrapper::VerticalScrollBarValue()
	{
		return _verticalScrollBar.Value();
	}

	double MainWrapper::HorizontalScrollBarMinimum()
	{
		return _horizontalScrollBar.Minimum();
	}

	double MainWrapper::VerticalScrollBarMinimum()
	{
		return _verticalScrollBar.Minimum();
	}

	double MainWrapper::HorizontalScrollBarMaximum()
	{
		return _horizontalScrollBar.Maximum();
	}

	double MainWrapper::VerticalScrollBarMaximum()
	{
		return _verticalScrollBar.Maximum();
	}

	double MainWrapper::HorizontalScrollBarViewportSize()
	{
		return _horizontalScrollBar.ViewportSize();
	}

	double MainWrapper::VerticalScrollBarViewportSize()
	{
		return _verticalScrollBar.ViewportSize();
	}

	winrt::Windows::Foundation::IAsyncOperation<winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation> MainWrapper::StartDragAsync(winrt::DUI::PointerPoint const &pointerPoint)
	{
		return _mouseCaptureElement.StartDragAsync(pointerPoint);
	}

	void MainWrapper::Show(bool /*visible*/)
	{
	}

	void MainWrapper::Destroy()
	{
	}

	void MainWrapper::SetPositionRelative(Scintilla::Internal::PRectangle /*rc*/, Wrapper const &/*wrapper*/)
	{
	}
}
