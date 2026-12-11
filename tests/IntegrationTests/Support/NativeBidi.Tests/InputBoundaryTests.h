// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

void CheckDrawingByteBoundaries(Environment &env) {
    std::vector<std::string> fixtures;
    const auto addNoncharacter = [&](uint32_t scalar) {
        wchar_t wide[2]{};
        const int length = scalar > 0xffff ? 2 : 1;
        if (length == 1) {
            wide[0] = static_cast<wchar_t>(scalar);
        } else {
            wide[0] = static_cast<wchar_t>(0xd800 + ((scalar - 0x10000) >> 10));
            wide[1] = static_cast<wchar_t>(0xdc00 + ((scalar - 0x10000) & 0x3ff));
        }
        char bytes[4]{};
        const int count = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, wide, length,
            bytes, sizeof(bytes), nullptr, nullptr);
        Require(count == (length == 1 ? 3 : 4), "Windows encodes the noncharacter fixture");
        fixtures.emplace_back(bytes, count);
    };
    for (uint32_t scalar = 0xfdd0; scalar <= 0xfdef; ++scalar) addNoncharacter(scalar);
    for (uint32_t plane = 0; plane <= 16; ++plane) {
        addNoncharacter((plane << 16) | 0xfffe);
        addNoncharacter((plane << 16) | 0xffff);
    }
    Require(fixtures.size() == 66, "Every Unicode noncharacter is represented");
    for (const auto malformed : {"\x80", "\xc0\xaf", "\xe0\x80\x80", "\xed\xa0\x80",
        "\xf4\x90\x80\x80", "\xe2", "\xe2\x82", "\xf0\x9f\x98"})
        fixtures.emplace_back(malformed);

    const auto prefix = Bytes(u8"אA");
    size_t fixtureIndex = 0;
    for (const auto &bytes : fixtures) {
        const bool noncharacter = fixtureIndex++ < 66;
        const auto text = prefix + bytes + 'B';
        std::vector<ParagraphFontRun> fonts;
        std::vector<ParagraphRepresentation> representations;
        // These are the production SurfaceD2D bridge's byte spans. The expected
        // Noncharacters are well-formed Unicode scalars. Only malformed bytes
        // require the per-byte replacement/representation policy.
        for (size_t start = 0; start < text.size();) {
            const size_t count = UTF8DrawBytes(text.data() + start, text.size() - start);
            fonts.push_back({start, count, env.format.Get()});
            if (start >= prefix.size() && start < prefix.size() + bytes.size()) {
                if (noncharacter) Require(count == bytes.size(), "Scintilla preserves each Unicode noncharacter scalar");
                else {
                    Require(count == 1, "Scintilla draws each malformed byte independently");
                    representations.push_back({start, count, 12});
                }
            }
            start += count;
        }
        for (const bool rtl : {false, true}) {
            DirectWriteParagraph paragraph(env.factory.Get(), text, env.format.Get(), fonts,
                representations, Options(rtl));
            Require(paragraph.IsValid() && paragraph.Length() == text.size(),
                "Font and representation spans accept all drawing byte boundaries");
            if (noncharacter) {
                const UINT32 units = bytes.size() == 4 ? 2 : 1;
                Require(paragraph.Utf16Position(prefix.size()) == 2 &&
                    paragraph.Utf16Position(prefix.size() + bytes.size()) == 2 + units &&
                    paragraph.Utf16Position(text.size()) == 3 + units &&
                    paragraph.BytePosition(2) == prefix.size() &&
                    paragraph.BytePosition(2 + units) == prefix.size() + bytes.size() &&
                    paragraph.BytePosition(3 + units) == text.size(),
                    "Noncharacter and following text preserve their Unicode scalar/UTF-16 boundaries");
                continue;
            }
            for (size_t index = 0; index <= bytes.size() + 1; ++index) {
                Require(paragraph.Utf16Position(prefix.size() + index) == 2 + index &&
                    paragraph.BytePosition(static_cast<UINT32>(2 + index)) == prefix.size() + index,
                    "Unsupported bytes and following text retain exact independent mapping");
            }
            const auto boxes = paragraph.RangeRectangles(prefix.size(), prefix.size() + bytes.size());
            float width = 0;
            for (const auto &box : boxes) width += box.width;
            Near(width, static_cast<float>(12 * bytes.size()),
                "Every byte representation retains its requested visible width");
        }
    }
    std::cout << "PASS: all 66 noncharacters preserve scalar boundaries; malformed UTF-8 retains independent byte representations.\n";
}


void CheckDistantPointEdges(Environment &env) {
    // Absolute edge expectations must not call HitTestPoint with the same
    // extreme input: Windows itself loses the edge in that case.
    const auto mixed = Bytes(u8"abc אבג def");
    for (const auto family : {L"Segoe UI", L"Consolas"})
    for (const float size : {14.0f, 18.666666f, 24.0f})
    for (const float width : {300.0f, static_cast<float>(0x7ffffff)})
    for (const float padding : {0.0f, 8.4f, 14.0f})
    for (const bool fullFont : {false, true}) {
        ComPtr<IDWriteTextFormat> format;
        CheckHR(env.factory->CreateTextFormat(family, nullptr, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_STYLE_NORMAL,
            DWRITE_FONT_STRETCH_NORMAL, size, L"en-US", &format), "Create distant-point actual font");
        auto options = Options(false, ParagraphWrap::None, width);
        options.trailingPadding = padding;
        std::vector<ParagraphFontRun> fonts;
        if (fullFont) fonts.push_back({0, mixed.size(), format.Get()});
        DirectWriteParagraph paragraph(env.factory.Get(), mixed, format.Get(), fonts, {}, options);
        Require(paragraph.IsValid(), "Distant-point actual paragraph is valid");
        for (const int offset : {0, 17, 91, 129, 256})
        for (const int32_t input : {-37, -4096, (std::numeric_limits<int32_t>::min)()}) {
            const auto x = static_cast<float>(static_cast<double>(input) - offset);
            Require(paragraph.HitTest(x, 17).position == 0 && paragraph.HitTest(x, 17, true).position == 0,
                "A physically remote left point stays at the known first Latin cluster for caret and character queries");
        }
    }

    size_t rowsChecked = 0;
    bool italicInkOverhangObserved = false;
    for (const auto family : {L"Segoe UI", L"Consolas", L"Times New Roman"})
    for (const auto style : {DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STYLE_ITALIC})
    for (const float size : {14.0f, 24.0f})
    for (const bool rtl : {false, true})
    for (const auto wrap : {ParagraphWrap::None, ParagraphWrap::Word, ParagraphWrap::Character})
    for (const auto &text : {Bytes(u8"abcdef"), Bytes(u8"abc אבג def"), Bytes(u8"אבג"), Bytes(u8"j abc אבג 😀e\u0301  j")}) {
        ComPtr<IDWriteTextFormat> format;
        CheckHR(env.factory->CreateTextFormat(family, nullptr, DWRITE_FONT_WEIGHT_NORMAL, style,
            DWRITE_FONT_STRETCH_NORMAL, size, L"en-US", &format), "Create row-edge actual font");
        const auto width = wrap == ParagraphWrap::None ? (rtl ? 300.0f : static_cast<float>(0x7ffffff)) : 75.0f;
        auto options = Options(rtl, wrap, width);
        options.leadingPadding = rtl ? 2.0f : 0.0f;
        options.trailingPadding = 8.4f;
        const std::array fonts{ParagraphFontRun{0, text.size(), format.Get()}};
        DirectWriteParagraph paragraph(env.factory.Get(), text, format.Get(), fonts, {}, options);
        Require(paragraph.IsValid() && paragraph.Layout(), "The short row-edge fixture uses a real ordinary DirectWrite layout");
        DWRITE_TEXT_METRICS textMetrics{};
        CheckHR(paragraph.Layout()->GetMetrics(&textMetrics), "Measure actual complete text advance bounds");
        DWRITE_OVERHANG_METRICS overhang{};
        CheckHR(paragraph.Layout()->GetOverhangMetrics(&overhang), "Measure actual italic ink overhang");
        italicInkOverhangObserved = italicInkOverhangObserved || (style == DWRITE_FONT_STYLE_ITALIC && overhang.left > 0);
        const auto wide = Wide(text);
        const auto byteAt = [&](UINT32 units) {
            if (!units) return size_t{0};
            const int count = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, wide.data(), static_cast<int>(units), nullptr, 0, nullptr, nullptr);
            Require(count > 0, "Independent Windows UTF-16 prefix converts to a byte position");
            return static_cast<size_t>(count);
        };
        struct Glyph {size_t start, end; float left, right; bool rtl;};
        std::vector<std::vector<Glyph>> glyphs(paragraph.Lines().size());
        for (UINT32 position = 0; position < wide.size(); ++position) {
            FLOAT x = 0, y = 0;
            DWRITE_HIT_TEST_METRICS metric{};
            CheckHR(paragraph.Layout()->HitTestTextPosition(position, FALSE, &x, &y, &metric),
                "Independent text-position geometry supplies a real cluster advance box");
            const auto start = byteAt(metric.textPosition);
            const auto end = byteAt(metric.textPosition + metric.length);
            Require(metric.width >= 0 && std::isfinite(metric.left) && std::isfinite(metric.left + metric.width),
                "Actual cluster geometry is finite and ordered");
            Require(metric.left >= textMetrics.left - 0.01f &&
                metric.left + metric.width <= textMetrics.left + textMetrics.widthIncludingTrailingWhitespace + 0.01f,
                "Cached global advance bounds enclose every wrapped row's actual cluster, including trailing whitespace");
            for (size_t row = 0; row < paragraph.Lines().size(); ++row) {
                const auto &line = paragraph.Lines()[row];
                if (start >= line.start && start < line.start + line.length) {
                    glyphs[row].push_back({start, end, metric.left, metric.left + metric.width, (metric.bidiLevel & 1) != 0});
                    break;
                }
            }
        }
        for (size_t row = 0; row < glyphs.size(); ++row) {
            if (glyphs[row].empty()) continue;
            ++rowsChecked;
            const auto left = std::min_element(glyphs[row].begin(), glyphs[row].end(), [](const Glyph &a, const Glyph &b) { return a.left < b.left; })->left;
            const auto right = std::max_element(glyphs[row].begin(), glyphs[row].end(), [](const Glyph &a, const Glyph &b) { return a.right < b.right; })->right;
            const auto y = paragraph.Lines()[row].top + paragraph.Lines()[row].height / 2;
            for (const bool edgeRight : {false, true})
            for (const float distance : {1.0f, 4096.0f, 2147483648.0f, 1.0e20f}) {
                const auto input = paragraph.DrawOriginX() + (edgeRight ? right + distance : left - distance);
                const auto caret = paragraph.HitTest(input, y);
                const auto character = paragraph.HitTest(input, y, true);
                bool caretMatches = false, characterMatches = false;
                for (const auto &glyph : glyphs[row]) {
                    if (std::abs((edgeRight ? glyph.right : glyph.left) - (edgeRight ? right : left)) >= 0.01f) continue;
                    characterMatches = characterMatches || character.position == glyph.start;
                    const auto expected = glyph.rtl == edgeRight ? glyph.start : glyph.end;
                    caretMatches = caretMatches || caret.position == expected ||
                        (glyph.left == glyph.right && (caret.position == glyph.start || caret.position == glyph.end));
                }
                Require(caretMatches && characterMatches,
                    "Remote point resolves an actual physical row edge, allowing only geometrically coincident bidi/zero-width affinities");
            }
            for (const auto &glyph : glyphs[row]) {
                if (glyph.right <= glyph.left) continue;
                for (const float fraction : {0.25f, 0.75f}) {
                    const auto x = glyph.left + (glyph.right - glyph.left) * fraction;
                    BOOL trailing = FALSE, inside = FALSE;
                    DWRITE_HIT_TEST_METRICS metric{};
                    CheckHR(paragraph.Layout()->HitTestPoint(x, y, &trailing, &inside, &metric), "Reference ordinary in-range cluster hit");
                    const auto actualX = x + paragraph.DrawOriginX();
                    Require(paragraph.HitTest(actualX, y).position == byteAt(metric.textPosition + (trailing ? metric.length : 0)) &&
                        paragraph.HitTest(actualX, y, true).position == byteAt(metric.textPosition),
                        "Ordinary in-range ligature/combining/fallback cluster and bidi behavior remains identical to native hit testing");
                }
            }
        }
    }
    Require(rowsChecked > 288 && italicInkOverhangObserved,
        "The distant-point matrix actually covers wrapped rows and an observed italic ink overhang");
    std::cout << "PASS: absolute distant-point row edges, 1080 original cases, normal cluster controls and observed italic overhang.\n";
}
