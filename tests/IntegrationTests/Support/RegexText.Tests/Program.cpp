// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include <windows.h>
#include "RegexText.h"
#include "RegexReplacement.h"
#include <algorithm>
#include <array>
#include <cstdio>
#include <memory>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

namespace
{
	void Check(bool condition, const char *description, const char *fixture = nullptr, size_t gap = 0, int64_t index = -1)
	{
		if (condition) return;
		std::string message(description);
		if (fixture) {
			message += "\n  fixture=" + std::string(fixture) + "; gap=" + std::to_string(gap);
			if (index >= 0) message += "; index=" + std::to_string(index);
		}
		throw std::runtime_error(message);
	}

	struct Text
	{
		UText value = UTEXT_INITIALIZER;
		~Text() { utext_close(&value); }
	};

	void CheckSource(std::string const &source, const char *fixture)
	{
		auto logical = source;
		std::replace(logical.begin(), logical.end(), '\r', '\n');
		// Every physical gap is tested, including the middle of a UTF-8 scalar.
		for (size_t gap = 0; gap <= source.size(); ++gap)
		{
			UErrorCode error = U_ZERO_ERROR;
			Text custom, reference, clone;
			WinUIEditor::OpenSplitText(&custom.value, {
				std::string_view(source.data(), gap), std::string_view(source.data() + gap, source.size() - gap)}, &error);
			utext_openUTF8(&reference.value, logical.data(), static_cast<int64_t>(logical.size()), &error);
			Check(U_SUCCESS(error), "open provider and counted UTF-8 reference", fixture, gap);
			for (size_t index = 0; index <= source.size(); ++index)
			{
				Check(utext_next32From(&custom.value, index) == utext_next32From(&reference.value, index), "forward scalar", fixture, gap, index);
				Check(utext_getNativeIndex(&custom.value) == utext_getNativeIndex(&reference.value), "forward native offset", fixture, gap, index);
				utext_setNativeIndex(&custom.value, index);
				utext_setNativeIndex(&reference.value, index);
				Check(utext_previous32(&custom.value) == utext_previous32(&reference.value), "backward scalar", fixture, gap, index);
				Check(utext_getNativeIndex(&custom.value) == utext_getNativeIndex(&reference.value), "backward native offset", fixture, gap, index);
			}
			utext_clone(&clone.value, &custom.value, false, true, &error);
			Check(U_SUCCESS(error), "independent shallow clone", fixture, gap);
			utext_setNativeIndex(&clone.value, 0);
			utext_setNativeIndex(&custom.value, static_cast<int64_t>(source.size()));
			Check(utext_getNativeIndex(&clone.value) == 0, "clone conversion buffer and position are independent", fixture, gap);

			error = U_ZERO_ERROR;
			const auto required = utext_extract(&custom.value, 0, source.size(), nullptr, 0, &error);
			Check(error == U_BUFFER_OVERFLOW_ERROR || source.empty(), "extraction preflight", fixture, gap);
			std::u16string actual(static_cast<size_t>(required) + 1, u'!');
			std::u16string expected(actual.size(), u'!');
			error = U_ZERO_ERROR;
			Check(utext_extract(&custom.value, 0, source.size(), actual.data(), required + 1, &error) == required && U_SUCCESS(error), "counted extraction", fixture, gap);
			utext_extract(&reference.value, 0, source.size(), expected.data(), required + 1, &error);
			Check(actual == expected && actual.back() == 0, "Unicode NUL and terminator extraction", fixture, gap);
			error = U_ZERO_ERROR;
			utext_extract(&custom.value, 0, source.size(), actual.data(), required, &error);
			Check(error == U_STRING_NOT_TERMINATED_WARNING, "exact capacity has no room for terminator", fixture, gap);
		}
	}

	void CheckMalformed()
	{
		const std::string source("\x80\xc0\xaf\xed\xa0\x80\xf4\x90\x80\x80\xe2\x82", 12);
		for (size_t gap = 0; gap <= source.size(); ++gap)
		{
			UErrorCode error = U_ZERO_ERROR;
			Text text;
			WinUIEditor::OpenSplitText(&text.value, {
				std::string_view(source.data(), gap), std::string_view(source.data() + gap, source.size() - gap)}, &error);
			for (size_t index = 0; index < source.size(); ++index)
			{
				Check(utext_next32From(&text.value, index) == 0xfffd, "invalid UTF-8 replaces exactly one byte", "malformed UTF-8", gap, index);
				Check(utext_getNativeIndex(&text.value) == static_cast<int64_t>(index + 1), "invalid UTF-8 always advances", "malformed UTF-8", gap, index);
			}
		}
	}

	void CheckIcuEmptyEnumeration()
	{
		using Interval = std::pair<int64_t, int64_t>;
		struct Fixture { const char16_t *pattern; std::string source; std::vector<Interval> expected; };
		for (const auto &fixture : std::array{
			Fixture{u"^|a", "a", {{0, 0}}}, Fixture{u"(?=a)|a", "a", {{0, 0}}},
			Fixture{u"a*", "a", {{0, 1}, {1, 1}}}, Fixture{u"a|(?<=a)", "a", {{0, 1}, {1, 1}}},
			Fixture{u"a|$", "a", {{0, 1}, {1, 1}}},
			Fixture{u"a*", "\xe4\xb8\xad" "a", {{0, 0}, {3, 4}, {4, 4}}}})
		{
			for (size_t gap = 0; gap <= fixture.source.size(); ++gap)
			{
				UErrorCode error = U_ZERO_ERROR;
				UParseError parse{};
				Text text;
				WinUIEditor::OpenSplitText(&text.value, {
					std::string_view(fixture.source.data(), gap), std::string_view(fixture.source.data() + gap, fixture.source.size() - gap)}, &error);
				auto matcher = std::unique_ptr<URegularExpression, decltype(&uregex_close)>(
					uregex_open(fixture.pattern, -1, UREGEX_MULTILINE, &parse, &error), uregex_close);
				Check(U_SUCCESS(error), "compile actual ICU empty/consuming fixture");
				uregex_setUText(matcher.get(), &text.value, &error);
				std::vector<Interval> actual;
				for (auto found = uregex_find64(matcher.get(), 0, &error); found && U_SUCCESS(error);
					found = uregex_findNext(matcher.get(), &error))
					actual.emplace_back(uregex_start64(matcher.get(), 0, &error), uregex_end64(matcher.get(), 0, &error));
				Check(U_SUCCESS(error) && actual == fixture.expected,
					"ICU enumerates touching end-boundary matches but advances past same-start consuming alternatives after empty matches");
			}
		}
	}
}

int main()
{
	const auto initialized = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
	try
	{
		Check(SUCCEEDED(initialized), "initialize Windows ICU worker COM");
		std::string source;
		for (int i = 0; i < 30; ++i) source.append("abc\xF0\x9F\x98\x80\xE4\xB8\xAD\r", 11);
		source.push_back(0);
		source.append("end");
		CheckSource(source, "Unicode/NUL");
		CheckSource("", "empty");
		// Regex still normalizes CR; the grapheme view of the same buffer
		// must treat a CRLF across the gap as one cluster.
		const WinUIEditor::SplitText split{ "a\r", "\nb" };
		const auto edges = WinUIEditor::GraphemeAt(split, 2, 0);
		Check(edges.start == 1 && edges.end == 3 &&
			WinUIEditor::GraphemeAt(split, 1, 1).end == 3 &&
			WinUIEditor::GraphemeAt(split, 3, -1).start == 1,
			"paint and navigation preserve the raw CRLF grapheme");
		const WinUIEditor::SplitText chinese{ "ab\xE4", "\xB8\xAD" "cd" };
		for (int offset : {3, 4}) {
			const auto inside = WinUIEditor::GraphemeAt(chinese, offset, 0);
			Check(inside.start == 2 && inside.end == 5 &&
				WinUIEditor::GraphemeAt(chinese, offset, -1).start == 2,
				"a byte inside a UTF-8 scalar must not include the preceding letter");
		}
		Check(WinUIEditor::GraphemeAt({ "xe\xCC", "\x81" }, 3, -1).start == 1,
			"a byte inside a combining mark still belongs to its base");
		const std::string flag = "\xF0\x9F\x87\xA8\xF0\x9F\x87\xB3";
		const std::string flagText = "x" + flag + flag + flag + flag + flag + flag + "x" + flag + flag + flag;
		const std::string_view flagView(flagText);
		const WinUIEditor::SplitText flags{ flagView.substr(0, 13), flagView.substr(13) };
		std::pair<int32_t, int32_t> regionalRun{};
		// Each pair spans 8 bytes. The runs start at 1 and 50.
		struct Probe { int offset, start, end; };
		constexpr Probe probes[] = {
			{21, 17, 25}, {25, -1, -1}, {45, 41, 49}, {33, -1, -1}, {29, 25, 33},
			{5, 1, 9}, {49, -1, -1}, {70, 66, 74}, {21, 17, 25}
		};
		for (const auto [offset, start, end] : probes) {
			const auto cached = WinUIEditor::GraphemeAt(flags, offset, 0, &regionalRun);
			Check(cached.start == start && cached.end == end,
				"repeated paint boundaries retain parity across directions, runs and gaps");
		}
		// Walk a run in both directions, including a gap inside a scalar.
		for (const size_t gap : {2U, 14U, 27U, 47U}) {
			const WinUIEditor::SplitText splitFlags{ flagView.substr(0, gap), flagView.substr(gap) };
			regionalRun = {};
			for (int pos = 1; pos < 49; pos += 8)
				Check(WinUIEditor::GraphemeAt(splitFlags, pos, 1, &regionalRun).end == pos + 8,
					"cached forward navigation must move one flag");
			for (int pos = 49; pos > 1; pos -= 8)
				Check(WinUIEditor::GraphemeAt(splitFlags, pos, -1, &regionalRun).start == pos - 8,
					"cached backward navigation must move one flag");
		}
		CheckMalformed();
		CheckIcuEmptyEnumeration();
		Check(WinUIEditor::CanonicalReplacementLiteral(L"\\r\\n") == L"\r", "one literal token folds CRLF");
		Check(WinUIEditor::CanonicalReplacementLiteral(L"\\r") + WinUIEditor::CanonicalReplacementLiteral(L"\\n") == L"\r\r",
			"independent literal tokens on either side of an empty capture retain both line breaks");
		std::string substitution;
		WinUIEditor::CanonicalReplacementSource("\r\n", substitution);
		Check(substitution == "\r\r", "source substitutions retain each logical newline without cross-token folding");
		CoUninitialize();
		std::puts("PASS: production UText gap/window boundaries, Unicode/native offsets, NUL, clones, extraction, malformed UTF-8 and actual ICU empty/consuming enumeration.");
		return 0;
	}
	catch (std::exception const &error)
	{
		if (SUCCEEDED(initialized)) CoUninitialize();
		std::printf("FAIL: %s\n", error.what());
		return 1;
	}
}
