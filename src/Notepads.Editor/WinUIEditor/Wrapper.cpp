// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include "pch.h"
#include "Wrapper.h"
#include "../scintilla/winui/NativeUiTrace.h"
#include "EditorBaseControl.h"
#include "CallTipWrapper.h"
#include "AutocompletionWrapper.h"
#include "Helpers.h"
#include <cmath>
#include <utility>

namespace WinUIEditor
{
	namespace
	{
		thread_local std::weak_ptr<ID3D11Device> sharedD3dDevice;
	}

	Wrapper::Wrapper(winrt::DUXC::Control const &control)
	{
		_control = control;
	}

	Wrapper::~Wrapper()
	{
		ReleaseAutocompletePopup(true);
	}

	winrt::com_ptr<::IVirtualSurfaceImageSourceNative> Wrapper::VsisNative()
	{
		return _vsisNative;
	}

	void Wrapper::VsisNative(winrt::com_ptr<::IVirtualSurfaceImageSourceNative> const &value)
	{
		if (!value)
		{
			RetireSurface();
			return;
		}
		// Validate the replacement before detaching the existing surface. Both
		// editor and call-tip retemplates pass through this ownership boundary.
		const auto withD2D = value.as<::ISurfaceImageSourceNativeWithD2D>();
		if (_vsisNative && _vsisNative != value)
			winrt::check_hresult(_vsisNative->RegisterForUpdatesNeeded(nullptr));
		_vsisNative = value;
		_sisNativeWithD2D = withD2D;
		++_surfaceGeneration;
	}

	void Wrapper::RetireSurface() noexcept
	{
		// Retire admission and both owning interfaces before native cleanup can
		// release a callback reentrantly. Failure cannot preserve a reference cycle
		// or escape a noexcept finalizer; live replacement still reports failure.
		const auto surface = std::exchange(_vsisNative, {});
		const auto withD2D = std::exchange(_sisNativeWithD2D, {});
		++_surfaceGeneration;
		if (surface) (void)surface->RegisterForUpdatesNeeded(nullptr);
	}

	winrt::com_ptr<::ISurfaceImageSourceNativeWithD2D> Wrapper::SisNativeWithD2D()
	{
		return _sisNativeWithD2D;
	}

	winrt::com_ptr<::ID2D1DeviceContext> Wrapper::D2dDeviceContext()
	{
		return _d2dDeviceContext;
	}

	void Wrapper::TrimDxgiDevice()
	{
		if (_dxgiDevice)
		{
			_dxgiDevice->Trim();
		}
	}

	float Wrapper::LogicalDpi()
	{
		return _logicalDpi;
	}

	void Wrapper::LogicalDpi(float value)
	{
		_logicalDpi = value;
	}

	int Wrapper::Width()
	{
		return _width;
	}

	void Wrapper::Width(int value)
	{
		_width = value;
	}

	int Wrapper::Height()
	{
		return _height;
	}

	void Wrapper::Height(int value)
	{
		_height = value;
	}

	void Wrapper::CreateGraphicsDevices(bool replaceDevice)
	{
		auto lease = sharedD3dDevice.lock();
		if (replaceDevice && _d3dLease && lease == _d3dLease)
		{
			sharedD3dDevice.reset();
			lease.reset();
		}
		if (!lease || FAILED(lease->GetDeviceRemovedReason()))
		{
			uint32_t creationFlags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;

			D3D_FEATURE_LEVEL featureLevels[] =
			{
				D3D_FEATURE_LEVEL_11_1,
				D3D_FEATURE_LEVEL_11_0,
				D3D_FEATURE_LEVEL_10_1,
				D3D_FEATURE_LEVEL_10_0,
				D3D_FEATURE_LEVEL_9_3,
				D3D_FEATURE_LEVEL_9_2,
				D3D_FEATURE_LEVEL_9_1,
			};

			// Create the Direct3D device
			winrt::com_ptr<ID3D11Device> d3dDevice;
			D3D_FEATURE_LEVEL supportedFeatureLevel;
			if (FAILED(D3D11CreateDevice(
				nullptr,
				D3D_DRIVER_TYPE_HARDWARE,
				0,
				creationFlags,
				featureLevels,
				ARRAYSIZE(featureLevels),
				D3D11_SDK_VERSION,
				d3dDevice.put(),
				&supportedFeatureLevel,
				nullptr)))
			{
				winrt::check_hresult(D3D11CreateDevice(
					nullptr,
					D3D_DRIVER_TYPE_WARP,
					0,
					creationFlags,
					featureLevels,
					ARRAYSIZE(featureLevels),
					D3D11_SDK_VERSION,
					d3dDevice.put(),
					&supportedFeatureLevel,
					nullptr));
			}
			lease = std::shared_ptr<ID3D11Device>(d3dDevice.detach(),
				[](ID3D11Device *value) noexcept { value->Release(); });
			sharedD3dDevice = lease;
		}

		// Get the Direct3D device.
		winrt::com_ptr<ID3D11Device> d3dDevice;
		d3dDevice.copy_from(lease.get());
		auto dxgiDevice = d3dDevice.as<IDXGIDevice3>();

		// Create the Direct2D device and a corresponding context
		winrt::com_ptr<ID2D1Device> d2dDevice;
		winrt::check_hresult(Scintilla::Internal::pD2DFactory->CreateDevice(dxgiDevice.get(), d2dDevice.put()));
		winrt::com_ptr<ID2D1DeviceContext> context;

		winrt::check_hresult(
			d2dDevice->CreateDeviceContext(
				D2D1_DEVICE_CONTEXT_OPTIONS_NONE,
				context.put()));

		// Associate the Direct2D device with the SurfaceImageSource
		winrt::check_hresult(SisNativeWithD2D()->SetDevice(d2dDevice.get()));
		_d2dDeviceContext = std::move(context);
		_dxgiDevice = std::move(dxgiDevice);
		_d3dLease = std::move(lease);
	}

	std::shared_ptr<Wrapper> Wrapper::CreateCallTipWindow(Scintilla::Internal::PRectangle /*rc*/, winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> const &scintilla)
	{
		auto theme{ winrt::DUX::ElementTheme::Default };
		winrt::DUX::XamlRoot xamlRoot{ nullptr };

		if (const auto control{ _control.get() })
		{
			if (_hasUac8)
			{
				// Needed for AppWindow
				// It should be fine if XamlRoot is not set on older versions pre-AppWindow and islands
				xamlRoot = control.XamlRoot();
			}
			if (_hasFcu)
			{
				// Todo: Live theme changes
				theme = control.ActualTheme(); // Todo: path without ActualTheme
			}
		}

		return CallTipWrapper::Create(scintilla, xamlRoot, _logicalDpi, theme);
	}

	void Wrapper::AdjustCallTipPadding(Scintilla::Internal::CallTip &callTip)
	{
		callTip.borderHeight = ::WinUIEditor::ConvertFromDipToPixelUnit(8, _logicalDpi / 96.f);
		callTip.insetX = ::WinUIEditor::ConvertFromDipToPixelUnit(10, _logicalDpi / 96.f);
	}

	bool Wrapper::TransformToRoot(float &x, float &y) const noexcept
	{
		if (!std::isfinite(x) || !std::isfinite(y)) return false;
		try
		{
			if (const auto element{ CoordinateElement() })
			{
				// Publish both coordinates only after the XAML transform succeeds.
				const auto relative{ element.TransformToVisual(nullptr).TransformPoint({ x, y }) };
				if (!std::isfinite(relative.X) || !std::isfinite(relative.Y)) return false;
				x = relative.X;
				y = relative.Y;
				return true;
			}
		}
		catch (winrt::hresult_error const &) { return false; }
		return false;
	}

	bool Wrapper::TransformFromRoot(float &x, float &y) const noexcept
	{
		if (!std::isfinite(x) || !std::isfinite(y)) return false;
		try {
			if (const auto element{ CoordinateElement() }) {
				const auto inverse = element.TransformToVisual(nullptr).Inverse();
				if (!inverse) return false;
				const auto relative = inverse.TransformPoint({ x, y });
				if (!std::isfinite(relative.X) || !std::isfinite(relative.Y)) return false;
				x = relative.X;
				y = relative.Y;
				return true;
			}
		}
		catch (winrt::hresult_error const &) { return false; }
		return false;
	}

	bool Wrapper::TransformToRoot(Scintilla::Internal::PRectangle &rectangle) const noexcept
	{
		try
		{
			const auto element{ CoordinateElement() };
			if (!element) return false;

			// Scintilla and UIA use physical pixels; XAML transforms use DIPs.
			const auto scale{ _logicalDpi / 96.f };
			if (!std::isfinite(scale) || scale <= 0 ||
				!std::isfinite(rectangle.left) || !std::isfinite(rectangle.top) ||
				!std::isfinite(rectangle.right) || !std::isfinite(rectangle.bottom) ||
				!std::isfinite(rectangle.Width()) || !std::isfinite(rectangle.Height()) ||
				rectangle.Width() < 0 || rectangle.Height() < 0) return false;
			const winrt::Windows::Foundation::Rect dips{
				static_cast<float>(rectangle.left / scale), static_cast<float>(rectangle.top / scale),
				static_cast<float>(rectangle.Width() / scale), static_cast<float>(rectangle.Height() / scale) };
			if (!std::isfinite(dips.X) || !std::isfinite(dips.Y) || !std::isfinite(dips.Width) || !std::isfinite(dips.Height)) return false;
			const auto relative{ element.TransformToVisual(nullptr).TransformBounds(dips) };
			if (!std::isfinite(relative.X) || !std::isfinite(relative.Y) || !std::isfinite(relative.Width) ||
				!std::isfinite(relative.Height) || relative.Width < 0 || relative.Height < 0) return false;
			const Scintilla::Internal::PRectangle transformed{
				static_cast<double>(relative.X) * scale, static_cast<double>(relative.Y) * scale,
				(static_cast<double>(relative.X) + relative.Width) * scale, (static_cast<double>(relative.Y) + relative.Height) * scale };
			if (!std::isfinite(transformed.left) || !std::isfinite(transformed.top) ||
				!std::isfinite(transformed.right) || !std::isfinite(transformed.bottom)) return false;
			rectangle = transformed;
			return true;
		}
		catch (winrt::hresult_error const &)
		{
			// A detached/closing XAML view has no usable text layout.
			return false;
		}
	}

	bool Wrapper::TransformToScreen(Scintilla::Internal::PRectangle &rectangle, WindowBounds &windowBounds) const noexcept
	{
		try
		{
			if (!TransformToRoot(rectangle)) return false;
			if (!windowBounds)
			{
				const auto window{ winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread() };
				if (!window) return false;
				NOTEPADS_EDITOR_TRACE(boundsTrace, WindowBounds);
				windowBounds = window.Bounds();
			}

			// TSF/CoreText require physical screen coordinates without XAML's UIA adapter.
			const auto scale{ _logicalDpi / 96.f };
			const auto &bounds = *windowBounds;
			rectangle = Scintilla::Internal::PRectangle{
				std::floor(rectangle.left + bounds.X * scale),
				std::floor(rectangle.top + bounds.Y * scale),
				std::ceil(rectangle.right + bounds.X * scale),
				std::ceil(rectangle.bottom + bounds.Y * scale) };
			return true;
		}
		catch (winrt::hresult_error const &)
		{
			return false;
		}
	}

	void Wrapper::ReleaseAutocompletePopup(bool apartmentClosed) noexcept
	{
		// Disconnect native selection callbacks before the popup can release its child.
		if (const auto child = _autocompletionWrapper.lock()) child->Retire(apartmentClosed);
		_autocompletionWrapper.reset();
		const auto popup = std::exchange(_autocompletionPopup, nullptr);
		if (!popup || apartmentClosed) return;
		try
		{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			++_popupCleanupCalls;
			if (_popupCleanupFault == 1) winrt::throw_hresult(RO_E_CLOSED);
#endif
			popup.Tag(winrt::box_value(false));
		}
		catch (...) {}
		try
		{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			++_popupCleanupCalls;
			if (_popupCleanupFault == 2) winrt::throw_hresult(RO_E_CLOSED);
#endif
			popup.IsOpen(false);
		}
		catch (...) { /* Teardown must also remain safe from a noexcept destructor. */ }
	}

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	bool Wrapper::ProbeAutocompleteCleanup(int failure, bool apartmentClosed)
	{
		const auto child = CreateAutocompletionWindow();
		_popupCleanupFault = failure;
		_popupCleanupCalls = 0;
		ReleaseAutocompletePopup(apartmentClosed);
		const auto calls = _popupCleanupCalls;
		_popupCleanupFault = 0;
		return !_autocompletionPopup && calls == (apartmentClosed ? 0 : 2);
	}
#endif

	std::shared_ptr<Wrapper> Wrapper::CreateAutocompletionWindow()
	{
		auto theme{ winrt::DUX::ElementTheme::Default };
		winrt::DUX::XamlRoot xamlRoot{ nullptr };

		if (const auto control{ _control.get() })
		{
			if (_hasUac8)
			{
				// Needed for AppWindow
				// It should be fine if XamlRoot is not set on older versions pre-AppWindow and islands
				xamlRoot = control.XamlRoot();
			}
			if (_hasFcu)
			{
				// Todo: Live theme changes
				theme = control.ActualTheme(); // Todo: path without ActualTheme
			}
		}

		if (!_autocompletionPopup)
		{
			_autocompletionPopup = {};

			if (_hasUac8)
			{
				// Per WinUI 3 source code, the shadow is added to the tooltip ContentPresenter for animation reasons
				// We add it to the popup level instead because it is easier and we are not animating tooltips
				// Setting translation on the tooltip level causes rendering to break when the popup is in some positions
				_autocompletionPopup.Shadow(winrt::DUX::Media::ThemeShadow{});
				_autocompletionPopup.Translation(winrt::Windows::Foundation::Numerics::float3{ 0, 0, 16 });
				// Needed for AppWindow
				_autocompletionPopup.ShouldConstrainToRootBounds(false);
				_autocompletionPopup.XamlRoot(xamlRoot);
			}
		}

		if (_hasUac8 && _autocompletionPopup.XamlRoot() != xamlRoot)
			_autocompletionPopup.XamlRoot(xamlRoot);
		_autocompletionPopup.RequestedTheme(theme);

		const auto wrapper{ AutocompletionWrapper::Create(_autocompletionPopup, _logicalDpi) };
		_autocompletionWrapper = std::static_pointer_cast<AutocompletionWrapper>(wrapper);

		wrapper->Show(false);

		return wrapper;
	}
}
