#pragma once

#include <unknwn.h>
#include <winrt/WinUIEditor.h>

namespace winrt::WinUIEditor::implementation
{
	struct TextRangeProvider;

	// Native, in-process identity only. The public text-range IID does not
	// distinguish our implementation from a TextBox or another provider.
	struct __declspec(uuid("baca40b1-d4c3-490a-bee9-9cd1af9a1133")) ITextRangeProviderIdentity : ::IUnknown
	{
		virtual TextRangeProvider *STDMETHODCALLTYPE GetImplementation() noexcept = 0;
	};

	struct TextRangeProvider : implements<TextRangeProvider, DUX::Automation::Provider::ITextRangeProvider,
		cloaked<ITextRangeProviderIdentity>>
	{
		TextRangeProvider(DUX::Automation::Provider::IRawElementProviderSimple const &peer, WinUIEditor::Editor const &editor, int64_t rangeStart, int64_t rangeEnd);
		TextRangeProvider *STDMETHODCALLTYPE GetImplementation() noexcept override { return this; }

		DUX::Automation::Provider::ITextRangeProvider Clone();
		bool Compare(DUX::Automation::Provider::ITextRangeProvider const &textRangeProvider);
		int32_t CompareEndpoints(DUX::Automation::Text::TextPatternRangeEndpoint const &endpoint, DUX::Automation::Provider::ITextRangeProvider const &textRangeProvider, DUX::Automation::Text::TextPatternRangeEndpoint const &targetEndpoint);
		void ExpandToEnclosingUnit(DUX::Automation::Text::TextUnit const &unit);
		DUX::Automation::Provider::ITextRangeProvider FindAttribute(int32_t attributeId, Windows::Foundation::IInspectable const &value, bool backward);
		DUX::Automation::Provider::ITextRangeProvider FindText(hstring const &text, bool backward, bool ignoreCase);
		Windows::Foundation::IInspectable GetAttributeValue(int32_t attributeId);
		void GetBoundingRectangles(com_array<double> &returnValue);
		DUX::Automation::Provider::IRawElementProviderSimple GetEnclosingElement();
		hstring GetText(int32_t maxLength);
		int32_t Move(DUX::Automation::Text::TextUnit const &unit, int32_t count);
		int32_t MoveEndpointByUnit(DUX::Automation::Text::TextPatternRangeEndpoint const &endpoint, DUX::Automation::Text::TextUnit const &unit, int32_t count);
		void MoveEndpointByRange(DUX::Automation::Text::TextPatternRangeEndpoint const &endpoint, DUX::Automation::Provider::ITextRangeProvider const &textRangeProvider, DUX::Automation::Text::TextPatternRangeEndpoint const &targetEndpoint);
		void Select();
		void AddToSelection();
		void RemoveFromSelection();
		void ScrollIntoView(bool alignToTop);
		com_array<DUX::Automation::Provider::IRawElementProviderSimple> GetChildren();


	private:
		struct CompatibleRange
		{
			// Keep the queried private interface alive for every access through
			// the borrowed implementation pointer, including after this returns.
			com_ptr<ITextRangeProviderIdentity> identity;
			TextRangeProvider *provider{};
			explicit operator bool() const noexcept { return provider != nullptr; }
		};
		static CompatibleRange TryGetCompatibleRange(DUX::Automation::Provider::ITextRangeProvider const &range,
			WinUIEditor::Editor const &editor);
		DUX::Automation::Provider::IRawElementProviderSimple _peer{ nullptr };
		weak_ref<WinUIEditor::Editor> _editor{ nullptr };
		int64_t _rangeStart;
		int64_t _rangeEnd;
	};
}
