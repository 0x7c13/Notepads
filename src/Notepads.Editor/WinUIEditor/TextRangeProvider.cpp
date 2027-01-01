// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include "pch.h"
#include "TextRangeProvider.h"
#include "EditorWrapper.h"
#include <utility>

using namespace winrt;
using namespace Windows::Foundation;
using namespace DUX;
using namespace DUX::Automation;
using namespace DUX::Automation::Peers;
using namespace DUX::Automation::Provider;
using namespace DUX::Automation::Text;

constexpr hresult XAML_E_NOT_SUPPORTED{ static_cast<int32_t>(0x80131515) };

namespace winrt::WinUIEditor::implementation
{
	namespace
	{
		int64_t CharacterBoundary(WinUIEditor::Editor const &editor, int64_t position)
		{
			// The document distinguishes valid multibyte scalars from standalone
			// bad bytes and applies the same policy to UTF-8 and legacy DBCS.
			return get_self<implementation::Editor>(editor)->AutomationCharacterBoundary(position, -1);
		}

		int64_t MoveCharacters(WinUIEditor::Editor const &editor, int64_t position, int32_t count)
		{
			const auto length{ editor.Length() };
			position = std::clamp(position, int64_t{ 0 }, length);
			const auto moved{ editor.PositionRelative(position, count) };
			// SCI_POSITIONRELATIVE deliberately returns zero past the document
			// end. Automation movement must instead stop at that end.
			return count > 0 && moved == 0 ? length : moved;
		}

		TextUnit SupportedUnit(TextUnit unit)
		{
			switch (unit)
			{
			case TextUnit::Format: return TextUnit::Word;
			case TextUnit::Page: return TextUnit::Document;
			case TextUnit::Character:
			case TextUnit::Word:
			case TextUnit::Line:
			case TextUnit::Paragraph:
			case TextUnit::Document: return unit;
			default: throw hresult_invalid_argument();
			}
		}

		struct UnitSpan
		{
			int64_t start;
			int64_t end;
		};

		UnitSpan CompleteScalarRange(WinUIEditor::Editor const &editor, int64_t start, int64_t end)
		{
			const auto length = editor.Length();
			start = std::clamp(start, int64_t{0}, length);
			end = std::clamp(end, start, length);
			const bool empty = start == end;
			// Stale byte offsets can fall inside a new scalar. Keep only complete
			// scalars within the old range, and keep empty ranges empty.
			start = get_self<implementation::Editor>(editor)->AutomationCharacterBoundary(start, 1);
			end = empty ? start : std::max(start, CharacterBoundary(editor, end));
			return {start, end};
		}

		UnitSpan UnitRange(WinUIEditor::Editor const &editor, int64_t position, TextUnit unit)
		{
			const auto length = editor.Length();
			position = std::clamp(position, int64_t{0}, length);
			if (unit == TextUnit::Document)
				return {0, length};
			if (length == 0 || (unit == TextUnit::Character && position == length))
				return {length, length};
			if (unit == TextUnit::Character)
			{
				// Match PositionRelative/CountCharacters: CR and LF are separate
				// scalars, whereas caret PositionAfter groups a CRLF pair.
				position = CharacterBoundary(editor, position);
				return {position, MoveCharacters(editor, position, 1)};
			}
			if (unit == TextUnit::Paragraph)
			{
				const auto line = editor.LineFromPosition(position);
				return {editor.PositionFromLine(line), editor.PositionFromLine(line + 1)};
			}
			const auto range = get_self<implementation::Editor>(editor)->AutomationUnitRange(position, unit == TextUnit::Word);
			return {range.start, range.end};
		}

		int32_t MovePosition(WinUIEditor::Editor const &editor, TextUnit unit, int32_t count, int64_t &position)
		{
			if (unit == TextUnit::Character)
			{
				position = CharacterBoundary(editor, position);
				const auto original = position;
				position = MoveCharacters(editor, position, count);
				const auto moved = editor.CountCharacters(std::min(original, position), std::max(original, position));
				return position < original ? -static_cast<int32_t>(moved) : static_cast<int32_t>(moved);
			}
			int32_t moved = 0;
			const auto length = editor.Length();
			const int direction = count > 0 ? 1 : -1;
			while (moved != count)
			{
				if ((direction > 0 && position == length) || (direction < 0 && position == 0))
					break;
				const auto range = UnitRange(editor, position, unit);
				auto next = direction > 0 ? range.end : range.start;
				if (direction < 0 && next == position)
					next = UnitRange(editor, editor.PositionBefore(position), unit).start;
				if (next == position)
					break;
				position = next;
				moved += direction;
			}
			return moved;
		}
	}

	TextRangeProvider::TextRangeProvider(IRawElementProviderSimple const &peer, WinUIEditor::Editor const &editor, int64_t rangeStart, int64_t rangeEnd)
		: _peer{ peer }, _editor{ editor }, _rangeStart{ rangeStart }, _rangeEnd{ rangeEnd }
	{
	}

	ITextRangeProvider TextRangeProvider::Clone()
	{
		return make<TextRangeProvider>(_peer, _editor.get(), _rangeStart, _rangeEnd);
	}

	TextRangeProvider::CompatibleRange TextRangeProvider::TryGetCompatibleRange(ITextRangeProvider const &range,
		WinUIEditor::Editor const &editor)
	{
		if (!editor) return {};
		auto identity = range.try_as<ITextRangeProviderIdentity>();
		const auto target = identity ? identity->GetImplementation() : nullptr;
		if (!target) return {};
		const auto targetEditor = target->_editor.get();
		if (!targetEditor || editor != targetEditor) return {};
		return {std::move(identity), target};
	}

	bool TextRangeProvider::Compare(ITextRangeProvider const &textRangeProvider)
	{
		const auto editor = _editor.get();
		const auto target = TryGetCompatibleRange(textRangeProvider, editor);
		return target && _rangeStart == target.provider->_rangeStart && _rangeEnd == target.provider->_rangeEnd;
	}

	int32_t TextRangeProvider::CompareEndpoints(TextPatternRangeEndpoint const &endpoint, ITextRangeProvider const &textRangeProvider, TextPatternRangeEndpoint const &targetEndpoint)
	{
		const auto editor = _editor.get();
		const auto target = TryGetCompatibleRange(textRangeProvider, editor);
		if (!target) throw hresult_invalid_argument();
		const auto thisEnd{ endpoint == TextPatternRangeEndpoint::Start ? _rangeStart : _rangeEnd };
		const auto targetEnd{ targetEndpoint == TextPatternRangeEndpoint::Start ? target.provider->_rangeStart : target.provider->_rangeEnd };
		// UIA requires ordering, not a byte distance. Narrowing a 64-bit
		// difference can reverse that ordering for large documents.
		return (thisEnd > targetEnd) - (thisEnd < targetEnd);
	}

	void TextRangeProvider::ExpandToEnclosingUnit(TextUnit const &unit)
	{
		const auto editor{ _editor.get() };
		if (!editor)
		{
			throw hresult_error{ E_POINTER };
		}

		const auto range = UnitRange(editor, _rangeStart, SupportedUnit(unit));
		_rangeStart = range.start;
		_rangeEnd = range.end;
	}

	ITextRangeProvider TextRangeProvider::FindAttribute(int32_t /*attributeId*/, IInspectable const &/*value*/, bool /*backward*/)
	{
		throw hresult_not_implemented{};
	}

	ITextRangeProvider TextRangeProvider::FindText(hstring const &text, bool backward, bool ignoreCase)
	{
		if (text.empty()) throw hresult_invalid_argument();
		const auto editor = _editor.get();
		if (!editor) throw hresult_error{ E_POINTER };
		const auto range = get_self<implementation::Editor>(editor)->AutomationFindText(
			_rangeStart, _rangeEnd, text, backward, ignoreCase);
		return range.start < 0 ? nullptr : make<TextRangeProvider>(_peer, editor, range.start, range.end);
	}

	IInspectable TextRangeProvider::GetAttributeValue(int32_t attributeId)
	{
		const auto editor{ _editor.get() };
		if (!editor)
		{
			throw hresult_error{ E_POINTER };
		}

		switch (static_cast<AutomationTextAttributesEnum>(attributeId))
		{
		case AutomationTextAttributesEnum::IsReadOnlyAttribute:
			return box_value(editor.ReadOnly());
		case AutomationTextAttributesEnum::CaretPositionAttribute:
		{
			const auto sel{ editor.MainSelection() };
			const auto caret{ editor.GetSelectionNCaret(sel) };
			if (caret < _rangeStart || caret > _rangeEnd)
			{
				// Unknown if caret is outside this text range
				// Todo: Not sure if this is the correct behavior
				return box_value(AutomationCaretPosition::Unknown);
			}
			const auto line{ editor.LineFromPosition(caret) };
			if (caret == editor.PositionFromLine(line))
			{
				return box_value(AutomationCaretPosition::BeginningOfLine);
			}
			else if (caret == editor.GetLineEndPosition(line))
			{
				return box_value(AutomationCaretPosition::EndOfLine);
			}
			else
			{
				return box_value(AutomationCaretPosition::Unknown);
			}
		}
		default:
			// Must throw instead of returning nullptr
			// https://github.com/microsoft/terminal/blob/main/src/cascadia/TerminalControl/XamlUiaTextRange.cpp#L141
			throw_hresult(XAML_E_NOT_SUPPORTED);
		}
	}

	void TextRangeProvider::GetBoundingRectangles(com_array<double> &returnValue)
	{
		const auto editor{ _editor.get() };
		if (!editor)
			throw hresult_error{ E_POINTER };
		// The native layout owns wrapping and bidi visual fragments. Convert its
		// clipped geometry with the live XAML transform, including current DPI
		// and window location, instead of the bounds captured with this range.
		const auto visual = get_self<implementation::Editor>(editor)->AutomationRangeRectangles(_rangeStart, _rangeEnd);
		std::vector<double> rectangles;
		rectangles.reserve(visual.size() * 4);
		for (const auto &rectangle : visual)
			rectangles.insert(rectangles.end(), { rectangle.left, rectangle.top, rectangle.Width(), rectangle.Height() });
		returnValue = com_array<double>(rectangles.begin(), rectangles.end());
	}

	IRawElementProviderSimple TextRangeProvider::GetEnclosingElement()
	{
		return _peer;
	}

	hstring TextRangeProvider::GetText(int32_t maxLength)
	{
		const auto editor{ _editor.get() };
		if (!editor)
		{
			throw hresult_error{ E_POINTER };
		}

		// Automation ranges can outlive edits. Clamp them to the current document,
		// and count Unicode characters rather than UTF-8 bytes for maxLength.
		const auto bounds = CompleteScalarRange(editor, _rangeStart, _rangeEnd);
		const auto start = bounds.start;
		auto end = bounds.end;
		if (maxLength == 0 || end == start)
		{
			return L"";
		}
		if (maxLength > 0)
		{
			end = std::min(end, MoveCharacters(editor, start, maxLength));
		}
		return get_self<implementation::Editor>(editor)->AutomationText(start, end);
	}

	int32_t TextRangeProvider::Move(TextUnit const &unit, int32_t count)
	{
		if (count == 0)
			return 0;
		const auto editor{ _editor.get() };
		if (!editor)
			throw hresult_error{ E_POINTER };
		const auto length{ editor.Length() };
		const auto oldStart{ std::clamp(_rangeStart, int64_t{ 0 }, length) };
		const auto oldEnd{ std::clamp(_rangeEnd, oldStart, length) };
		const auto supported = SupportedUnit(unit);
		const bool degenerate = oldStart == oldEnd;
		// Normalize at the original start, then move. Normalization itself is
		// not counted, and a failed movement must leave the original range alone.
		auto position = degenerate ? oldStart : UnitRange(editor, oldStart, supported).start;
		const auto normalizedStart = position;
		auto moved = MovePosition(editor, supported, count, position);
		if (!degenerate && position == length && moved > 0)
		{
			const auto finalCharacter = supported == TextUnit::Character
				? MoveCharacters(editor, length, -1) : editor.PositionBefore(length);
			position = UnitRange(editor, finalCharacter, supported).start;
			if (supported == TextUnit::Character)
				moved = static_cast<int32_t>(editor.CountCharacters(normalizedStart, position));
			else
				--moved;
		}
		if (moved != 0)
		{
			const auto range = degenerate ? UnitSpan{position, position} : UnitRange(editor, position, supported);
			_rangeStart = range.start;
			_rangeEnd = range.end;
		}
		return moved;
	}

	int32_t TextRangeProvider::MoveEndpointByUnit(TextPatternRangeEndpoint const &endpoint, TextUnit const &unit, int32_t count)
	{
		if (count == 0)
			return 0;
		const auto editor{ _editor.get() };
		if (!editor)
			throw hresult_error{ E_POINTER };
		const auto length{ editor.Length() };
		const auto oldPosition{ std::clamp(endpoint == TextPatternRangeEndpoint::Start ? _rangeStart : _rangeEnd,
			int64_t{ 0 }, length) };
		auto newPosition = oldPosition;
		const auto moved = MovePosition(editor, SupportedUnit(unit), count, newPosition);
		if (moved == 0)
			return 0;
		if (endpoint == TextPatternRangeEndpoint::Start)
		{
			_rangeStart = newPosition;
			_rangeEnd = std::max(_rangeStart, std::clamp(_rangeEnd, int64_t{ 0 }, length));
		}
		else
		{
			_rangeEnd = newPosition;
			_rangeStart = std::min(_rangeEnd, std::clamp(_rangeStart, int64_t{ 0 }, length));
		}
		return moved;
	}

	void TextRangeProvider::MoveEndpointByRange(TextPatternRangeEndpoint const &endpoint, ITextRangeProvider const &textRangeProvider, TextPatternRangeEndpoint const &targetEndpoint)
	{
		const auto editor = _editor.get();
		const auto target = TryGetCompatibleRange(textRangeProvider, editor);
		if (!target) throw hresult_invalid_argument();
		const auto src{ targetEndpoint == TextPatternRangeEndpoint::Start ? target.provider->_rangeStart : target.provider->_rangeEnd };
		if (endpoint == TextPatternRangeEndpoint::Start)
		{
			_rangeStart = src;
			if (_rangeStart > _rangeEnd)
			{
				_rangeEnd = _rangeStart;
			}
		}
		else
		{
			_rangeEnd = src;
			if (_rangeStart > _rangeEnd)
			{
				_rangeStart = _rangeEnd;
			}
		}
	}

	void TextRangeProvider::Select()
	{
		const auto editor{ _editor.get() };
		if (!editor)
		{
			throw hresult_error{ E_POINTER };
		}

		const auto range = CompleteScalarRange(editor, _rangeStart, _rangeEnd);
		editor.SetSelection(range.end, range.start);
	}

	void TextRangeProvider::AddToSelection()
	{
		const auto editor{ _editor.get() };
		if (!editor)
		{
			throw hresult_error{ E_POINTER };
		}

		const auto range = CompleteScalarRange(editor, _rangeStart, _rangeEnd);
		editor.AddSelection(range.end, range.start);
	}

	void TextRangeProvider::RemoveFromSelection()
	{
		const auto editor{ _editor.get() };
		if (!editor)
		{
			throw hresult_error{ E_POINTER };
		}

		const auto range = CompleteScalarRange(editor, _rangeStart, _rangeEnd);
		const auto count{ editor.Selections() };
		for (auto i{ 0 }; i < count; i++)
		{
			if (range.start == editor.GetSelectionNStart(i)
				&& range.end == editor.GetSelectionNEnd(i))
			{
				editor.DropSelectionN(i);
				return;
			}
		}
	}

	void TextRangeProvider::ScrollIntoView(bool /*alignToTop*/)
	{
		const auto editor{ _editor.get() };
		if (!editor)
		{
			throw hresult_error{ E_POINTER };
		}

		// Todo: You would want primary to be the caret and secondary to be anchor rather than start and end
		// Todo: see if we can honor alignToTop
		const auto range = CompleteScalarRange(editor, _rangeStart, _rangeEnd);
		editor.ScrollRange(range.end, range.start);
	}

	com_array<IRawElementProviderSimple> TextRangeProvider::GetChildren()
	{
		return {};
	}
}
