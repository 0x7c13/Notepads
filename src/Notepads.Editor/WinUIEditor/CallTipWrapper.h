#pragma once

#include "Wrapper.h"

namespace WinUIEditor
{
	class CallTipWrapper : public Wrapper, public std::enable_shared_from_this<CallTipWrapper>
	{
	public:
		CallTipWrapper(winrt::DUXC::Control const &control);

		void Show(bool visible) override;
		void Destroy() noexcept override;
		void Retire(bool apartmentClosed) noexcept;
		void SetRetired(std::function<void(Wrapper const *)> callback) { _retiredCallback = std::move(callback); }
		bool Retired() const noexcept { return _retired; }
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		winrt::DUXC::Primitives::Popup PopupForDiagnostics() const { return _popup.get(); }
#endif
		void SetPositionRelative(Scintilla::Internal::PRectangle rc, Wrapper const &wrapper) override;
		static std::shared_ptr<Wrapper> Create(winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> const &scintilla, winrt::DUX::XamlRoot const &xamlRoot, float logicalDpi, winrt::DUX::ElementTheme theme);

	private:
		winrt::weak_ref<winrt::DUXC::Primitives::Popup> _popup{ nullptr };
		std::function<void(Wrapper const *)> _retiredCallback;
		bool _retired{};
	};
}
