// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include "pch.h"
#include "CallTipControl.h"
#if __has_include("CallTipControl.g.cpp")
#include "CallTipControl.g.cpp"
#endif
#include "EditorWrapper.h"
#include "Helpers.h"
#include <exception>
#include <cmath>
#include <limits>
//#include "CallTipControlAutomationPeer.h"

using namespace ::WinUIEditor;
using namespace winrt;
using namespace DUX;
using namespace DUX::Automation::Peers;
using namespace DUX::Controls;
using namespace DUX::Controls::Primitives;
using namespace DUX::Input;
using namespace DUX::Media;
using namespace DUX::Media::Imaging;
using namespace Windows::Foundation;
using namespace Windows::Foundation::Collections;
using namespace Windows::System;
using namespace Windows::Graphics::Display;
using namespace Windows::ApplicationModel;

namespace winrt::WinUIEditor::implementation
{
	CallTipControl::CallTipControl(winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> const &scintilla)
	{
		DefaultStyleKey(winrt::box_value(L"WinUIEditor.CallTipControl"));

		_scintilla = scintilla;

		_wrapper = std::make_shared<::WinUIEditor::CallTipWrapper>(*this);

		const Border imageTarget{};
		imageTarget.Name(L"ImageTarget");
		Content(imageTarget);

		Loaded({ this, &CallTipControl::OnLoaded });
		Unloaded({ this, &CallTipControl::OnUnloaded });

		if (!_hasXamlRoot)
		{
			_displayInformation = DisplayInformation::GetForCurrentView();
		}
	}

	CallTipControl::~CallTipControl()
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (DiagnosticDestruction) DiagnosticDestruction(::GetCurrentThreadId(), _owningThreadId,
			_diagnosticFinalReleaseThread, _owningApartmentDisconnected);
#endif
		// A disconnected owner has no live UI entries. Its sole EditorBase
		// owner retires the raw native windows before releasing the core; do
		// not race that owner's gated retirement from this child destructor.
		if (!_owningApartmentDisconnected)
		{
			_scintilla->ForgetCallTipWindow(_wrapper.get());
			_wrapper->RetireSurface();
		}
		_vsisNative = nullptr;
	}

	winrt::fire_and_forget CallTipControl::final_release(std::unique_ptr<CallTipControl> self) noexcept
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		self->_diagnosticFinalReleaseThread = ::GetCurrentThreadId();
#endif
		if (::GetCurrentThreadId() == self->_owningThreadId) co_return;
		try
		{
			// Do not block a finalizer/worker while returning the live call-tip
			// identity and its Scintilla fields to their owning apartment.
			co_await winrt::resume_background();
			co_await self->_owningApartment;
		}
		catch (winrt::hresult_error const &error)
		{
			if (!::WinUIEditor::IsApartmentDisconnected(error.code())) std::terminate();
			// Only this failed owner-return proves no UI callbacks remain.
			// EditorBase owns and serializes core retirement; this child only
			// releases its references and skips native identity writes below.
			self->_owningApartmentDisconnected = true;
		}
	}

	void CallTipControl::OnLoaded(IInspectable const &/*sender*/, DUX::RoutedEventArgs const &/*args*/)
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		++DiagnosticLoadedCalls;
#endif
		// Following pattern from https://github.com/microsoft/microsoft-ui-xaml/blob/a7183df20367bc0e2b8c825430597a5c1e6871b6/dev/WebView2/WebView2.cpp#L1556

		_isLoaded = true;

		if (!IsLoadedCompat())
		{
			return;
		}

		_xamlRootChangedRevoker.revoke();
		_dpiChangedRevoker.revoke();
		if (const auto root = _hasXamlRoot ? XamlRoot() : nullptr)
		{
			UpdateDpi(static_cast<float>(root.RasterizationScale()));
			_xamlRootChangedRevoker = root.Changed(auto_revoke, { get_weak(), &CallTipControl::XamlRoot_Changed });
		}
		else
		{
			UpdateDpi(static_cast<float>(_displayInformation ? _displayInformation.RawPixelsPerViewPixel() : 1.0));
			if (_displayInformation)
				_dpiChangedRevoker = _displayInformation.DpiChanged(auto_revoke, { get_weak(), &CallTipControl::DisplayInformation_DpiChanged });
		}
	}

	void CallTipControl::OnUnloaded(IInspectable const &/*sender*/, DUX::RoutedEventArgs const &/*args*/)
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		++DiagnosticUnloadedCalls;
#endif
		_isLoaded = false;

		if (IsLoadedCompat())
		{
			return;
		}

		// Revoke the source actually selected at load, including a display
		// fallback on a platform that supports nullable XamlRoot.
		_xamlRootChangedRevoker.revoke();
		_dpiChangedRevoker.revoke();
	}

	bool CallTipControl::IsLoadedCompat()
	{
		if (_hasIsLoaded)
		{
			return IsLoaded();
		}
		else
		{
			return _isLoaded;
		}
	}

	void CallTipControl::DisplayInformation_DpiChanged(DisplayInformation const &sender, IInspectable const &/*args*/)
	{
		UpdateDpi(static_cast<float>(sender.RawPixelsPerViewPixel()));
	}

	void CallTipControl::XamlRoot_Changed(DUX::XamlRoot const &sender, XamlRootChangedEventArgs const &/*args*/)
	{
		UpdateDpi(static_cast<float>(sender.RasterizationScale()));
	}

	void CallTipControl::UpdateDpi(float dpiScale)
	{
		if (_wrapper->Retired() || !std::isfinite(dpiScale) || dpiScale <= 0) return;
		if (_dpiScale != dpiScale)
		{
			_wrapper->LogicalDpi(dpiScale * 96);
			_dpiScale = dpiScale;
			if (const auto target = Content().try_as<FrameworkElement>())
				UpdateSurfaceSize({ static_cast<float>(target.ActualWidth()), static_cast<float>(target.ActualHeight()) });
		}
	}

	void CallTipControl::OnApplyTemplate()
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		++DiagnosticTemplateCalls;
#endif
		if (_wrapper->Retired()) return;
		__super::OnApplyTemplate();

		const auto root = _hasXamlRoot ? XamlRoot() : nullptr;
		UpdateDpi(static_cast<float>(root ? root.RasterizationScale() :
			_displayInformation ? _displayInformation.RawPixelsPerViewPixel() : 1.0));

		const VirtualSurfaceImageSource virtualSurfaceImageSource{ 0, 0 };

		_wrapper->VsisNative(virtualSurfaceImageSource.as<::IVirtualSurfaceImageSourceNative>());
		_vsisNative = _wrapper->VsisNative();
		try
		{
			_wrapper->Width(0);
			_wrapper->Height(0);
			_wrapper->CreateGraphicsDevices();
			check_hresult(_vsisNative->RegisterForUpdatesNeeded(winrt::make_self<Scintilla::Internal::CallTipCallback>(_wrapper, _scintilla).get()));
		}
		catch (...)
		{
			_wrapper->RetireSurface();
			_vsisNative = nullptr;
			throw;
		}

		// The SurfaceImageSource object's underlying
		// ISurfaceImageSourceNativeWithD2D object will contain the completed bitmap.

		if (const auto imageTarget{ Content().try_as<Border>() })
		{
			_imageTargetSizeChangedRevoker = imageTarget.SizeChanged(auto_revoke, { get_weak(), &CallTipControl::ImageTarget_SizeChanged });

			//_wrapper->SetMouseCaptureElement(imageTarget);

			const ImageBrush brush{};
			brush.ImageSource(virtualSurfaceImageSource);
			imageTarget.Background(brush);
			UpdateSurfaceSize({ static_cast<float>(imageTarget.ActualWidth()), static_cast<float>(imageTarget.ActualHeight()) });
		}

		// Todo: Evaluate if this is an appropriate place to add this event (and other code in this method)
		_suspendingRevoker = Application::Current().Suspending(auto_revoke, { get_weak(), &CallTipControl::Application_Suspending });
	}

	void CallTipControl::OnTapped(DUX::Input::TappedRoutedEventArgs const &e)
	{
		if (const auto originalSource{ e.OriginalSource().try_as<winrt::DUX::FrameworkElement>() };
			originalSource && originalSource.Name() == L"ImageTarget")
		{
			const auto pt{ e.GetPosition(originalSource) };
			_scintilla->HandleCallTipClick(_wrapper.get(), { pt.X * _dpiScale, pt.Y * _dpiScale });
		}
		else
		{
			_scintilla->HandleCallTipClick(_wrapper.get(), { -1, -1 });
		}
	}

	void CallTipControl::OnPointerMoved(DUX::Input::PointerRoutedEventArgs const &e)
	{
		__super::OnPointerMoved(e);

		if (const auto originalSource{ e.OriginalSource().try_as<winrt::DUX::FrameworkElement>() };
			originalSource && originalSource.Name() == L"ImageTarget")
		{
			const auto pt{ e.GetCurrentPoint(originalSource).Position() };
			_scintilla->HandleCallTipPointerMove(_wrapper.get(), { pt.X * _dpiScale, pt.Y * _dpiScale });
		}
		else
		{
			_scintilla->HandleCallTipPointerMove(_wrapper.get(), { -1, -1 });
		}
	}

	void CallTipControl::OnPointerPressed(DUX::Input::PointerRoutedEventArgs const &e)
	{
		__super::OnPointerPressed(e);

		Focus(FocusState::Pointer);
	}

	void CallTipControl::OnPointerReleased(DUX::Input::PointerRoutedEventArgs const &e)
	{
		__super::OnPointerReleased(e);

		e.Handled(true); // Prevents control from losing focus on pointer released
	}

	AutomationPeer CallTipControl::OnCreateAutomationPeer()
	{
		//return make<CallTipControlAutomationPeer>(*this);
		return __super::OnCreateAutomationPeer(); // Todo: implement automation peer
	}

	std::shared_ptr<::WinUIEditor::CallTipWrapper> CallTipControl::Wrapper()
	{
		return _wrapper;
	}

	void CallTipControl::ImageTarget_SizeChanged(IInspectable const &/*sender*/, SizeChangedEventArgs const &args)
	{
		UpdateSurfaceSize(args.NewSize());
	}

	void CallTipControl::UpdateSurfaceSize(Size size)
	{
		if (_wrapper->Retired() || !_vsisNative) return;
		int width, height;
		if (!TryConvertDipSizeToPixels(size, _dpiScale, width, height)) return;
		if (width != _wrapper->Width() || height != _wrapper->Height())
		{
			check_hresult(_vsisNative->Resize(width, height));
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			++DiagnosticSurfaceResizes;
#endif
			_wrapper->Width(width);
			_wrapper->Height(height);
		}
	}

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	void CallTipControl::ProbeSurfaceSizing()
	{
		const auto require = [](bool value, const char *message) { if (!value) throw std::runtime_error(message); };
		const auto target = Content().as<FrameworkElement>();
		require(!_wrapper->Retired() && target.ActualWidth() > 0 && target.ActualHeight() > 0 && _dpiScale > 0,
			"The call-tip surface fixture needs its actual arranged, active child.");
		const auto originalDpi = _dpiScale;
		struct RestoreDpi { CallTipControl &control; float dpi;
			~RestoreDpi() noexcept { try { control.UpdateDpi(dpi); } catch (...) {} }
		} restore{*this, originalDpi};
		const auto matches = [&] {
			return _wrapper->Width() == static_cast<int>(std::floor(target.ActualWidth() * _dpiScale + 0.5)) &&
				_wrapper->Height() == static_cast<int>(std::floor(target.ActualHeight() * _dpiScale + 0.5));
		};
		const auto beforeTemplate = DiagnosticSurfaceResizes;
		OnApplyTemplate();
		require(DiagnosticSurfaceResizes > beforeTemplate && matches(),
			"An actual sized call-tip retemplate failed to resize its new zero-size VSIS without SizeChanged.");
		const auto beforeDpi = DiagnosticSurfaceResizes;
		UpdateDpi(originalDpi * 2);
		require(DiagnosticSurfaceResizes > beforeDpi && matches() && _wrapper->LogicalDpi() == originalDpi * 192,
			"A real DPI-only change did not refresh the call-tip's actual backing surface pixels.");
		const auto beforeInvalid = DiagnosticSurfaceResizes;
		UpdateDpi(std::numeric_limits<float>::quiet_NaN());
		UpdateDpi(std::numeric_limits<float>::infinity());
		UpdateDpi(0);
		UpdateDpi(-1);
		UpdateSurfaceSize({std::numeric_limits<float>::quiet_NaN(), 1});
		require(DiagnosticSurfaceResizes == beforeInvalid && _dpiScale == originalDpi * 2 && matches(),
			"Invalid call-tip DPI/size input mutated a live backing surface.");
		UpdateDpi(originalDpi);
		require(matches(), "The call-tip surface fixture did not restore its original physical dimensions.");
	}
#endif

	void CallTipControl::Application_Suspending(IInspectable const &/*sender*/, SuspendingEventArgs const &/*args*/)
	{
		// Required or crashes on resume
		// https://learn.microsoft.com/en-us/windows/uwp/gaming/directx-and-xaml-interop
		// https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_3/nf-dxgi1_3-idxgidevice3-trim
		// Todo: Should ClearResources get called too? https://github.com/microsoft/Win2D/blob/master/winrt/lib/drawing/CanvasDevice.cpp#L1040
		_wrapper->TrimDxgiDevice();
	}
}
