// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#pragma once

#include "Wrapper.h"

namespace WinUIEditor
{
	class AutocompletionWrapper : public Wrapper, public std::enable_shared_from_this<AutocompletionWrapper>
	{
	public:
		AutocompletionWrapper(winrt::DUXC::Control const &control);

		void Show(bool visible) noexcept override;
		void Destroy() noexcept override;
		void Retire(bool apartmentClosed) noexcept;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		bool RetiredForDiagnostics() const noexcept { return _retired && !_delegate; }
#endif
		void SetPositionRelative(Scintilla::Internal::PRectangle rc, Wrapper const &wrapper) override;
		static std::shared_ptr<Wrapper> Create(winrt::DUXC::Primitives::Popup const &popup, float logicalDpi);

		void Append(winrt::hstring const &text);
		void Clear() noexcept;
		int SelectedIndex();
		void SelectedIndex(int value);

		void SetListBoxDelegate(Scintilla::Internal::IListBoxDelegate *delegate);
		void NotifyDoubleClick();
		void NotifySelectionChange();

	private:
		winrt::weak_ref<winrt::DUXC::Primitives::Popup> _popup{ nullptr };
		Scintilla::Internal::IListBoxDelegate *_delegate{ nullptr };
		bool _retired{};
		uint64_t _showGeneration{};
		bool _hasFcu{ winrt::Windows::Foundation::Metadata::ApiInformation::IsApiContractPresent(L"Windows.Foundation.UniversalApiContract", 5) }; // Todo: Make static
	};
}
