// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include <algorithm>
#include <array>
#include <cstdint>
#include <limits>
#include <stdexcept>
#include "TextStoreConversions.h"

size_t CheckTextStoreConversions() {
    using namespace Scintilla::Internal::TextStoreConversions;
    size_t checks = 0;
    const auto require = [&](bool valid) {
        if (!valid) throw std::runtime_error("Text-store conversion boundary regression.");
        ++checks;
    };
    struct Utf8Case { std::string_view bytes; std::wstring expected; };
    for (const auto &fixture : std::array{
        Utf8Case{"", L""}, Utf8Case{"\xc3(", L"\xfffd("}, Utf8Case{"\xe1\x80", L"\xfffd\xfffd"},
        Utf8Case{"\xc0\xaf", L"\xfffd\xfffd"}, Utf8Case{"\xf0\x9f\x98", L"\xfffd\xfffd\xfffd"},
        Utf8Case{"a\x80" "b", L"a\xfffd" L"b"}, Utf8Case{"\xf0\x9f\x98\x80", L"\xd83d\xde00"},
        Utf8Case{"\xef\xbf\xbf", L"\xffff"}, Utf8Case{"\xef\xb7\x90", L"\xfdd0"},
        Utf8Case{"\xf0\x9f\xbf\xbf", L"\xd83f\xdfff"}, Utf8Case{std::string_view("a\0b", 3), std::wstring(L"a\0b", 3)}}) {
        std::wstring decoded;
        AppendUtf16(fixture.bytes, decoded);
        require(decoded == fixture.expected && CountUtf16Units(fixture.bytes) == fixture.expected.size());
    }
    LONG result = 42;
    for (const auto &fixture : std::array{
        Utf8Case{std::string_view("\x81 ", 2), L"\x30fb "},
        Utf8Case{std::string_view("\x81\n" "a", 3), L"\x30fb\na"},
        Utf8Case{std::string_view("\x82\xa0\n\x82\xa2", 5), L"\x3042\n\x3044"}}) {
        std::wstring decoded(CountDocumentUnits(932, fixture.bytes), L'\0');
        require(WriteDocumentUtf16(932, fixture.bytes, decoded.data()) && decoded == fixture.expected);
        require(decoded.size() == fixture.expected.size());
    }
    {
        const std::string_view bytes("\x82\xa0", 2);
        std::wstring decoded(CountDocumentUnits(0, bytes), L'\0');
        require(WriteDocumentUtf16(932, 0, bytes, decoded.data()) && decoded == L"\x30fb\xf8f0");
        require(CountDocumentUnits(932, bytes) == 1 && decoded.size() == 2);
    }
    for (const auto value : {int64_t{0}, int64_t{1}, int64_t{2147483647}}) {
        require(TryAcp(value, result) && result == value);
    }
    for (const auto value : {int64_t{-1}, int64_t{2147483648}, INT64_MIN, INT64_MAX}) {
        result = 42;
        require(!TryAcp(value, result) && result == 42);
    }
    struct Addition { LONG start; int64_t delta; bool valid; LONG expected; };
    for (const auto test : std::array{
        Addition{0, 2147483647, true, 2147483647}, Addition{2147483647, 1, false, 0},
        Addition{2147483647, -2147483647, true, 0}, Addition{0, -1, false, 0},
        Addition{8, -3, true, 5}, Addition{8, 3, true, 11},
        Addition{1, INT64_MAX, false, 0}, Addition{2147483647, INT64_MIN, false, 0},
        Addition{-1, 1, false, 0}, Addition{2147483640, 7, true, 2147483647}}) {
        result = 42;
        require(TryAcpAdd(test.start, test.delta, result) == test.valid);
        require(result == (test.valid ? test.expected : 42));
    }
    require(ValidRange(0, 0, 0));
    require(ValidRange(2147483647, 2147483647, 2147483647));
    require(!ValidRange(0, 0, -1) && !ValidRange(0, 0, int64_t{2147483648}));
    require(!ValidRange(-1, 0, 10) && !ValidRange(5, 4, 10) && !ValidRange(0, 11, 10));

    LONG first = 41, last = 42;
    require(TryAcpRange(0, MaximumAcp, first, last) && first == 0 && last == MaximumAcp);
    first = 41; last = 42;
    // QueryInsert may snap a surrogate midpoint past the largest valid ACP.
    require(!TryAcpRange(MaximumAcp, MaximumAcp + 1, first, last) && first == 41 && last == 42);
    require(!TryAcpRange(5, 4, first, last) && first == 41 && last == 42);
    for (const bool inserted : {false, true}) {
        TS_TEXTCHANGE notification{41, 42, 43};
        require(TryTextNotification(MaximumAcp - 1, 1, inserted, notification));
        require(notification.acpStart == MaximumAcp - 1 &&
            notification.acpOldEnd == MaximumAcp - (inserted ? 1 : 0) &&
            notification.acpNewEnd == MaximumAcp - (inserted ? 0 : 1));
        notification = {41, 42, 43};
        require(!TryTextNotification(MaximumAcp, 1, inserted, notification) &&
            notification.acpStart == 41 && notification.acpOldEnd == 42 && notification.acpNewEnd == 43);
        require(!TryTextNotification(0, MaximumAcp + 1, inserted, notification));
        require(!TryTextNotification(0, -1, inserted, notification));
    }

    struct ReplacementCase { int64_t length; LONG start, end; int64_t inserted; bool valid; LONG newEnd, newLength; };
    struct Composition { TS_TEXTCHANGE first, next, expected; };
    for (const auto fixture : std::array{
        Composition{{0, 1, 0}, {0, 0, 1}, {0, 1, 1}}, // Overtype, equal UTF-16 lengths.
        Composition{{0, 2, 0}, {0, 0, 1}, {0, 2, 1}}, // Overtype a supplementary scalar.
        Composition{{3, 3, 4}, {0, 0, 1}, {0, 3, 5}}, // Disjoint carets, descending order.
        Composition{{0, 0, 1}, {4, 4, 5}, {0, 3, 5}}, // Same carets, ascending coordinates.
        Composition{{10, 10, 20}, {18, 25, 18}, {10, 15, 18}}, // Delete partly inserted text and old suffix.
        Composition{{10, 20, 12}, {0, 2, 1}, {0, 20, 11}}, // Edit before an earlier replacement.
        Composition{{2, 5, 2}, {2, 2, 4}, {2, 5, 4}}}) {
        TS_TEXTCHANGE actual{41, 42, 43};
        require(TryComposeTextChanges(fixture.first, fixture.next, actual) &&
            actual.acpStart == fixture.expected.acpStart && actual.acpOldEnd == fixture.expected.acpOldEnd &&
            actual.acpNewEnd == fixture.expected.acpNewEnd);
    }
    {
        TS_TEXTCHANGE unchanged{41, 42, 43};
        require(TryComposeTextChanges({0, 0, 2147483647}, {2147483647, 2147483647, 2147483647}, unchanged) &&
            unchanged.acpStart == 0 && unchanged.acpOldEnd == 0 && unchanged.acpNewEnd == 2147483647);
        unchanged = {41, 42, 43};
        require(!TryComposeTextChanges({0, 2147483647, 0}, {1, 2, 1}, unchanged) &&
            unchanged.acpStart == 41 && unchanged.acpOldEnd == 42 && unchanged.acpNewEnd == 43);
    }
    for (const auto test : std::array{
        ReplacementCase{10, 2, 5, 2, true, 4, 9},
        ReplacementCase{10, 2, 5, 0, true, 2, 7},
        ReplacementCase{2147483647, 2147483646, 2147483647, 1, true, 2147483647, 2147483647},
        ReplacementCase{2147483647, 2147483645, 2147483647, 2, true, 2147483647, 2147483647},
        ReplacementCase{2147483647, 0, 2147483647, 1, true, 1, 1},
        ReplacementCase{2147483647, 2147483647, 2147483647, 1, false, 0, 0},
        ReplacementCase{2147483647, 0, 0, 1, false, 0, 0},
        ReplacementCase{0, 0, 0, 0, true, 0, 0},
        ReplacementCase{10, 5, 4, 1, false, 0, 0},
        ReplacementCase{10, -1, 4, 1, false, 0, 0},
        ReplacementCase{10, 0, 11, 1, false, 0, 0},
        ReplacementCase{10, 0, 0, -1, false, 0, 0},
        ReplacementCase{10, 0, 0, INT64_MAX, false, 0, 0},
        ReplacementCase{10, 0, 0, 4294967295, false, 0, 0},
        ReplacementCase{2147483648, 0, 1, 0, false, 0, 0}}) {
        Replacement actual{42, 43};
        require(TryReplacement(test.length, test.start, test.end, test.inserted, actual) == test.valid);
        require(actual.end == (test.valid ? test.newEnd : 42) && actual.length == (test.valid ? test.newLength : 43));
    }

    struct Change { int64_t length; LONG oldEnd; int64_t actualEnd, removed, inserted; TS_TEXTCHANGE expected; LONG insertionStart{}; };
    for (const auto test : std::array{
        Change{10, 5, 4, 3, 2, {2, 5, 4}, 2}, // Ordinary replacement.
        Change{10, 5, 2, 3, 0, {2, 5, 2}, 2}, // Deletion.
        Change{10, 10, 12, 0, 2, {10, 10, 12}, 10}, // Append.
        Change{10, 7, 7, 2, 1, {6, 8, 7}, 6}, // Another row shifted the main selection.
        Change{10, 7, 5, 2, 1, {4, 6, 5}, 4}, // Another row shortened the prefix.
        Change{10, 10, 12, 1, 1, {0, 10, 12}, 11}, // Corrected old end is outside the old document.
        Change{9, 9, 11, 0, 1, {0, 9, 11}, 10}, // EOF insertion plus another caret: retain [10,11), not [0,11).
        Change{6, 6, 10, 0, 2, {0, 6, 10}, 8}, // A surrogate pair inserted at both carets.
        Change{2147483647, 2147483647, 2147483640, 20, 1, {0, 2147483647, 2147483640}, 2147483639},
        Change{10, 5, 1, 5, 2, {0, 5, 1}, 0}}) { // An input transformation shortened the insertion.
        TextChangeResult actual{};
        require(TryTextChange(test.length, test.oldEnd, test.actualEnd, test.removed, test.inserted, actual));
        require(actual.change.acpStart == test.expected.acpStart && actual.change.acpOldEnd == test.expected.acpOldEnd &&
            actual.change.acpNewEnd == test.expected.acpNewEnd);
        // The Classic TSF caller returns this range independently of change.
        // Using change.acpStart here would incorrectly include existing text.
        require(actual.insertionStart == test.insertionStart && actual.insertionEnd == test.actualEnd && actual.change.acpNewEnd == test.actualEnd);
    }
    for (const auto test : std::array{
        Change{10, 11, 5, 0, 1, {}}, Change{-1, 0, 0, 0, 0, {}},
        Change{10, 5, -1, 0, 1, {}}, Change{10, 5, 2147483648, 0, 1, {}},
        Change{10, 5, 5, -1, 1, {}}, Change{10, 5, 5, 0, INT64_MIN, {}}}) {
        TextChangeResult actual{{1, 2, 3}, 4};
        require(!TryTextChange(test.length, test.oldEnd, test.actualEnd, test.removed, test.inserted, actual));
        require(actual.change.acpStart == 1 && actual.change.acpOldEnd == 2 && actual.change.acpNewEnd == 3 && actual.insertionStart == 4);
    }

    // Exercise the exact CoreText accumulation helper, including stalled and
    // malformed successful readers. A failure never publishes partial text.
    const std::wstring source(300, L'x');
    std::wstring collected = L"old";
    size_t calls = 0;
    require(ReadTextRange(0, static_cast<LONG>(source.size()), collected,
        [&](LONG start, LONG end, WCHAR *plain, ULONG capacity, ULONG *plainCount,
            TS_RUNINFO *, ULONG, ULONG *runCount, LONG *next) -> HRESULT {
            ++calls;
            *plainCount = std::min<ULONG>(capacity, static_cast<ULONG>(end - start));
            std::copy_n(source.data() + start, *plainCount, plain);
            *runCount = 1;
            *next = start + *plainCount;
            return S_OK;
        }));
    require(collected == source && calls == 3);
    for (int fault = 0; fault < 7; ++fault) {
        collected = L"unchanged";
        require(!ReadTextRange(1, 2, collected,
            [fault](LONG start, LONG end, WCHAR *plain, ULONG, ULONG *plainCount,
                TS_RUNINFO *, ULONG, ULONG *runCount, LONG *next) -> HRESULT {
                plain[0] = L'x';
                *plainCount = fault == 3 ? 129 : fault == 6 ? 0 : 1;
                *runCount = fault == 4 ? 34 : 1;
                *next = fault == 0 ? start : fault == 1 ? start - 1 : fault == 2 ? end + 1 : end;
                return fault == 5 ? E_FAIL : S_OK;
            }));
        require(collected == L"unchanged");
    }
    require(ReadTextRange(2, 2, collected, [](auto...) -> HRESULT { return E_FAIL; }) && collected.empty());
    require(!ReadTextRange(-1, 2, collected, [](auto...) -> HRESULT { return S_OK; }));

    struct Bounds { double left, top, right, bottom; RECT expected; };
    for (const auto test : std::array{
        Bounds{1, 2, 3, 4, {1, 2, 3, 4}},
        Bounds{-10.25, -4.75, 20.25, 15.5, {-11, -5, 21, 16}},
        Bounds{-1.9, -2.1, -0.1, -0.01, {-2, -3, 0, 0}},
        Bounds{0, 0, 0, 0, {0, 0, 0, 0}},
        Bounds{-2147483648.0, -2147483648.0, 2147483647.0, 2147483647.0,
            {-2147483647L - 1, -2147483647L - 1, 2147483647, 2147483647}}}) {
        RECT actual{};
        require(EnclosingRect(test.left, test.top, test.right, test.bottom, actual));
        require(EqualRect(&actual, &test.expected) != FALSE);
    }
    const double nan = std::numeric_limits<double>::quiet_NaN();
    const double infinity = std::numeric_limits<double>::infinity();
    for (const auto test : std::array{
        Bounds{nan, 0, 1, 1, {}}, Bounds{0, nan, 1, 1, {}},
        Bounds{0, 0, nan, 1, {}}, Bounds{0, 0, 1, nan, {}},
        Bounds{-infinity, 0, 1, 1, {}}, Bounds{0, 0, infinity, 1, {}},
        Bounds{-2147483648.25, 0, 1, 1, {}}, Bounds{0, 0, 2147483647.25, 1, {}},
        Bounds{0, -2147483648.25, 1, 1, {}}, Bounds{0, 0, 1, 2147483647.25, {}},
        Bounds{2, 0, 1, 1, {}}, Bounds{0, 2, 1, 1, {}}}) {
        RECT actual{1, 2, 3, 4};
        require(!EnclosingRect(test.left, test.top, test.right, test.bottom, actual));
        require(actual.left == 1 && actual.top == 2 && actual.right == 3 && actual.bottom == 4);
    }
    return checks;
}
