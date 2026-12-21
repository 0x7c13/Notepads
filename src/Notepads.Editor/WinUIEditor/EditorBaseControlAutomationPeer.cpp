// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include "pch.h"
#include "EditorBaseControlAutomationPeer.h"
#include "EditorBaseControlAutomationPeer.g.cpp"
#include "TextRangeProvider.h"
#include "Helpers.h"
#include "EditorBaseControl.h"
#include <UIAutomationCore.h>
#include <UIAutomationCoreApi.h>
#include <algorithm>
#include <limits>

using namespace ::WinUIEditor;
using namespace winrt;
using namespace Windows::Foundation;
using namespace DUX::Automation;
using namespace DUX::Automation::Peers;
using namespace DUX::Automation::Provider;
using namespace DUX::Automation::Text;

namespace winrt::WinUIEditor::implementation
{
	using ITextRangeProvider = DUX::Automation::Provider::ITextRangeProvider;
	using IRawElementProviderSimple = DUX::Automation::Provider::IRawElementProviderSimple;
	using SupportedTextSelection = DUX::Automation::SupportedTextSelection;

	// Value is a single, unbounded string. UIA clients routinely request it
	// while inspecting a window, including when no editor text is needed.
	// Keep Text/Text2 ranges available for documents above this byte budget.
	static constexpr int64_t MaximumValueBytes = 1024 * 1024;

	EditorBaseControlAutomationPeer::EditorBaseControlAutomationPeer(WinUIEditor::EditorBaseControl const &owner) : base_type(owner)
	{
		_textRevision = get_self<EditorBaseControl>(owner)->DocumentRevision();
		_updateUIRevoker = owner.Editor().UpdateUI(auto_revoke, { get_weak(), &EditorBaseControlAutomationPeer::Editor_UpdateUI });
	}

	void EditorBaseControlAutomationPeer::Editor_UpdateUI(Editor const &/*sender*/, UpdateUIEventArgs const &args)
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (DiagnosticUpdateUI) DiagnosticUpdateUI(this);
#endif
		const auto owner = Owner().try_as<WinUIEditor::EditorBaseControl>();
		if (!owner || get_self<EditorBaseControl>(owner)->IsFinalized()) return;
		// https://github.com/microsoft/terminal/blob/main/src/cascadia/TerminalControl/TermControlAutomationPeer.cpp#L133
		if (static_cast<int>(static_cast<Update>(args.Updated()) & Update::Content))
		{
			// Scintilla's Content flag also includes styling and marker changes.
			// Notify assistive technology only when the document text changed.
			const auto revision = get_self<EditorBaseControl>(owner)->DocumentRevision();
			if (revision != _textRevision)
			{
				_textRevision = revision;
				this->RaiseAutomationEvent(AutomationEvents::TextPatternOnTextChanged);
			}
		}
		if (static_cast<int>(static_cast<Update>(args.Updated()) & Update::Selection))
		{
			this->RaiseAutomationEvent(AutomationEvents::TextPatternOnTextSelectionChanged);
		}
	}

	WinUIEditor::EditorBaseControl EditorBaseControlAutomationPeer::RequireOwner()
	{
		const auto owner = Owner().try_as<WinUIEditor::EditorBaseControl>();
		if (!owner) winrt::throw_hresult(static_cast<HRESULT>(UIA_E_ELEMENTNOTAVAILABLE));
		// Geometry methods deliberately return empty results for an attached
		// peer whose owner is retired; active document APIs use GetLiveEditor.
		return owner;
	}

	hstring EditorBaseControlAutomationPeer::GetLocalizedControlTypeCore()
	{
		// Edit is a standard UIA control type; XAML supplies its localized name.
		return __super::GetLocalizedControlTypeCore();
	}

	IInspectable EditorBaseControlAutomationPeer::GetPatternCore(PatternInterface const &patternInterface)
	{
		// Todo: Should we forward scroll elements? https://learn.microsoft.com/en-us/windows/apps/design/accessibility/custom-automation-peers#forwarding-patterns-from-sub-elements
		switch (patternInterface)
		{
		case PatternInterface::TextEdit:
		case PatternInterface::Text:
		case PatternInterface::Text2:
			return *this;
		case PatternInterface::Value:
			if (RequireOwner().Editor().Length() > MaximumValueBytes) return nullptr;
			return *this;
		default:
			return __super::GetPatternCore(patternInterface);
		}
	}

	hstring EditorBaseControlAutomationPeer::GetClassNameCore()
	{
		return hstring{ name_of<WinUIEditor::EditorBaseControl>() };
	}

	AutomationControlType EditorBaseControlAutomationPeer::GetAutomationControlTypeCore()
	{
		return AutomationControlType::Edit;
	}

	ITextRangeProvider EditorBaseControlAutomationPeer::DocumentRange()
	{
		// Todo: Look at how WinUI 2 handles GetImpl in automation peers
		const auto editor{ RequireOwner().Editor() };
		return make<TextRangeProvider>(ProviderFromPeer(*this), editor, 0, editor.Length());
	}

	SupportedTextSelection EditorBaseControlAutomationPeer::SupportedTextSelection()
	{
		const auto editor{ RequireOwner().Editor() };
		return editor.MultipleSelection() ? SupportedTextSelection::Multiple : SupportedTextSelection::Single;
	}

	com_array<ITextRangeProvider> EditorBaseControlAutomationPeer::GetSelection()
	{
		const auto editor{ RequireOwner().Editor() };
		const auto n{ static_cast<uint32_t>(editor.Selections()) };
		com_array<ITextRangeProvider> arr(n, nullptr);
		for (uint32_t i{ 0 }; i < n; i++)
		{
			const auto start{ editor.GetSelectionNStart(i) };
			const auto end{ editor.GetSelectionNEnd(i) };
			arr[i] = make<TextRangeProvider>(ProviderFromPeer(*this), editor, start, end);
		}
		return arr;
	}

	com_array<ITextRangeProvider> EditorBaseControlAutomationPeer::GetVisibleRanges()
	{
		const auto owner = RequireOwner();
		const auto visible = get_self<EditorBaseControl>(owner)->AutomationVisibleLineRanges();
		if (visible.empty()) return {};
		const auto editor = owner.Editor();
		std::vector<ITextRangeProvider> ranges;
		ranges.reserve(visible.size());
		for (const auto &range : visible)
			ranges.push_back(make<TextRangeProvider>(ProviderFromPeer(*this), editor, range.start, range.end));
		return com_array<ITextRangeProvider>(ranges.begin(), ranges.end());
	}

	ITextRangeProvider EditorBaseControlAutomationPeer::RangeFromChild(IRawElementProviderSimple const &/*childElement*/)
	{
		// Todo: Does this need to be implemented?
		return nullptr;
	}

	ITextRangeProvider EditorBaseControlAutomationPeer::RangeFromPoint(Point const &screenLocation)
	{
		const auto owner = RequireOwner();
		Point point = screenLocation;
		if (!get_self<EditorBaseControl>(owner)->AutomationPointFromRoot(point)) return nullptr;
		const auto editor = owner.Editor();
		// Finite points beyond the native coordinate range still request the
		// nearest caret. Clamp in double so INT32_MAX is represented exactly.
		const auto coordinate = [](float value) noexcept {
			return static_cast<int32_t>(std::clamp(static_cast<double>(value),
				static_cast<double>((std::numeric_limits<int32_t>::min)()), static_cast<double>((std::numeric_limits<int32_t>::max)())));
		};
		const auto pos{ editor.PositionFromPoint(coordinate(point.X), coordinate(point.Y)) };

		return make<TextRangeProvider>(ProviderFromPeer(*this), editor, pos, pos);
	}

	ITextRangeProvider EditorBaseControlAutomationPeer::GetActiveComposition()
	{
		// Todo: implement
		throw hresult_not_implemented{};
	}

	ITextRangeProvider EditorBaseControlAutomationPeer::GetConversionTarget()
	{
		// Todo: implement
		throw hresult_not_implemented{};
	}

	ITextRangeProvider EditorBaseControlAutomationPeer::RangeFromAnnotation(IRawElementProviderSimple const &/*annotationElement*/)
	{
		// Todo: implement
		throw hresult_not_implemented{};
	}

	ITextRangeProvider EditorBaseControlAutomationPeer::GetCaretRange(bool &isActive)
	{
		const auto editor{ RequireOwner().Editor() };

		isActive = editor.Focus();

		// A rectangle's visible corner may lie inside a merged logical island.
		const auto pos{ editor.SelectionMode() == WinUIEditor::SelectionMode::Rectangle ?
			editor.RectangularSelectionCaret() : editor.GetSelectionNCaret(editor.MainSelection()) };

		return make<TextRangeProvider>(ProviderFromPeer(*this), editor, pos, pos);
	}

	bool EditorBaseControlAutomationPeer::IsReadOnly()
	{
		const auto owner{ RequireOwner() };
		const auto editor{ owner.Editor() };

		return !owner.IsEnabled() || editor.ReadOnly();
	}

	hstring EditorBaseControlAutomationPeer::Value()
	{
		const auto editor{ RequireOwner().Editor() };

		// A client may still hold a provider obtained before the document grew.
		const auto length = editor.Length();
		if (length > MaximumValueBytes) winrt::throw_hresult(static_cast<HRESULT>(UIA_E_NOTSUPPORTED));
		return editor.GetText(length);
	}

	void EditorBaseControlAutomationPeer::SetValue(hstring const &value)
	{
		const auto owner{ RequireOwner() };
		const auto editor{ owner.Editor() };

		if (!owner.IsEnabled()) winrt::throw_hresult(static_cast<HRESULT>(UIA_E_ELEMENTNOTENABLED));
		if (editor.ReadOnly() || owner.HasTextStoreLock()) winrt::throw_hresult(static_cast<HRESULT>(UIA_E_INVALIDOPERATION));
		if (editor.Length() > MaximumValueBytes) winrt::throw_hresult(static_cast<HRESULT>(UIA_E_NOTSUPPORTED));
		// Use the same counted replacement as native paste. SCI_SETTEXT is
		// NUL-terminated and would truncate an automation-supplied value.
		editor.SelectAll();
		editor.PasteText(value);
	}
}
