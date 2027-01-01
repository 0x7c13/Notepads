// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#pragma once

#include <optional>
#include <winrt/Windows.Foundation.h>

namespace Scintilla::Internal
{
	class ScintillaWinUI;
	extern ID2D1Factory1 *pD2DFactory;
}

namespace WinUIEditor
{
	class AutocompletionWrapper;

	class Wrapper
	{
		// Outlive this wrapper's private graphics references.
		std::shared_ptr<ID3D11Device> _d3dLease;

	public:
		uint64_t SurfaceGeneration() const noexcept { return _surfaceGeneration; }
		winrt::com_ptr<::IVirtualSurfaceImageSourceNative> VsisNative();
		void VsisNative(winrt::com_ptr<::IVirtualSurfaceImageSourceNative> const &value);
		void RetireSurface() noexcept;
		winrt::com_ptr<::ISurfaceImageSourceNativeWithD2D> SisNativeWithD2D();
		winrt::com_ptr<::ID2D1DeviceContext> D2dDeviceContext();
		void TrimDxgiDevice();
		float LogicalDpi();
		void LogicalDpi(float value);
		int Width();
		void Width(int value);
		int Height();
		void Height(int value);

		void CreateGraphicsDevices(bool replaceDevice = false);

		std::shared_ptr<Wrapper> CreateCallTipWindow(Scintilla::Internal::PRectangle rc, winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> const &scintilla);
		std::shared_ptr<Wrapper> CreateAutocompletionWindow();
		virtual void SetPositionRelative(Scintilla::Internal::PRectangle rc, Wrapper const &wrapper) = 0;

		virtual void Show(bool visible) = 0;
		virtual void Destroy() = 0;
		void AdjustCallTipPadding(Scintilla::Internal::CallTip &callTip);

		bool TransformToRoot(float &x, float &y) const noexcept;
		bool TransformFromRoot(float &x, float &y) const noexcept;
		bool TransformToRoot(Scintilla::Internal::PRectangle &rectangle) const noexcept;
		using WindowBounds = std::optional<winrt::Windows::Foundation::Rect>;
		bool TransformToScreen(Scintilla::Internal::PRectangle &rectangle, WindowBounds &windowBounds) const noexcept;

		void ReleaseAutocompletePopup(bool apartmentClosed = false) noexcept;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		bool ProbeAutocompleteCleanup(int failure, bool apartmentClosed);
		std::shared_ptr<AutocompletionWrapper> AutocompleteForDiagnostics() { return _autocompletionWrapper.lock(); }
		winrt::DUXC::Primitives::Popup AutocompletePopupForDiagnostics() { return _autocompletionPopup; }
#endif

		// Font used for arrows in folding column markers. Stored here to allow retrieval from SurfaceD2D
		// Do not access outside of GetChevronFontFromSurface
		std::shared_ptr<Scintilla::Internal::Font> chevronFont{ nullptr };
		Scintilla::Internal::XYPOSITION chevronFontSize{ -1.0 };

	protected:
		virtual winrt::DUX::UIElement CoordinateElement() const { return _control.get(); }
		Wrapper(winrt::DUXC::Control const &control);
		~Wrapper();
		winrt::weak_ref<winrt::DUXC::Control> _control{ nullptr };

	private:
		uint64_t _surfaceGeneration{};
		winrt::com_ptr<IVirtualSurfaceImageSourceNative> _vsisNative{ nullptr };
		winrt::com_ptr<::ISurfaceImageSourceNativeWithD2D> _sisNativeWithD2D{ nullptr };
		winrt::com_ptr<::ID2D1DeviceContext> _d2dDeviceContext{ nullptr };
		winrt::com_ptr<::IDXGIDevice3> _dxgiDevice{ nullptr };
		float _logicalDpi{ 96.f };
		int _width{ 0 };
		int _height{ 0 };
		bool _hasUac8{ winrt::Windows::Foundation::Metadata::ApiInformation::IsApiContractPresent(L"Windows.Foundation.UniversalApiContract", 8) }; // Todo: Make static
		bool _hasFcu{ winrt::Windows::Foundation::Metadata::ApiInformation::IsApiContractPresent(L"Windows.Foundation.UniversalApiContract", 5) }; // Todo: Make static
		winrt::DUXC::Primitives::Popup _autocompletionPopup{ nullptr };
		std::weak_ptr<AutocompletionWrapper> _autocompletionWrapper;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		int _popupCleanupFault{}, _popupCleanupCalls{};
#endif
	};
}
