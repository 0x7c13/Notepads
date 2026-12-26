// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

ComPtr<IDWriteTextLayout> DrawingLayoutReference(Environment &env, IDWriteTextFormat *format,
    std::wstring_view text, float width, float height) {
    ComPtr<IDWriteTextLayout> result;
    CheckHR(env.factory->CreateTextLayout(text.data(), static_cast<UINT32>(text.size()),
        format, width, height, &result), "Independent uncached drawing layout");
    ComPtr<IDWriteTypography> typography;
    CheckHR(env.factory->CreateTypography(&typography), "Independent WinUI typography");
    for (const auto feature : {DWRITE_FONT_FEATURE_TAG_STANDARD_LIGATURES, DWRITE_FONT_FEATURE_TAG_CONTEXTUAL_LIGATURES,
        DWRITE_FONT_FEATURE_TAG_CONTEXTUAL_ALTERNATES, DWRITE_FONT_FEATURE_TAG_KERNING, DWRITE_FONT_FEATURE_TAG_TABULAR_FIGURES})
        CheckHR(typography->AddFontFeature({feature, 1}), "Independent font feature");
    CheckHR(result->SetTypography(typography.Get(), {0, static_cast<UINT32>(text.size())}), "Independent layout typography");
    return result;
}

void CheckMeasuredPrefixLayout(Environment &env, IDWriteTextFormat *format) {
    {
        DirectWriteTextWidthCache numbers(env.factory.Get(), format);
        DirectWritePrefixLayouts pending(env.factory.Get());
        DirectWriteTextLayoutCache labels(env.factory.Get(), format);
        const float labelWidth = numbers.Get(L"123456", &pending);
        unsigned misses = 0;
        const auto label = labels.Get(L"123456", labelWidth, 32.5f, nullptr, &pending, LayoutUse::ExternalClip, &misses);
        Require(label && label->GetMaxWidth() == 10000.0f && misses == 0,
            "The margin reuses its measured number without another layout");
        const auto exact = labels.Get(L"123456", labelWidth, 32.5f);
        Require(exact && exact->GetMaxWidth() == labelWidth && exact->GetMaxHeight() == 32.5f &&
            label->GetMaxWidth() == 10000.0f, "Exact bounds never mutate the shared margin layout");
    }
    constexpr std::wstring_view text = L"工具执行结果 中文 😀 office AV e\u0301 \U0001F469\u200D\U0001F4BB 123456 ";
    DirectWritePrefixLayouts prefixes(env.factory.Get());
    DirectWriteTextLayoutCache cache(env.factory.Get(), format);
    bool configured = false;
    auto measured = CreateDrawingTextLayout(env.factory.Get(), format, text, 10000, 1000, &configured);
    Require(measured && configured, "A verified prefix uses fully configured typography");
    std::array<DWRITE_CLUSTER_METRICS, 100> clusters{};
    UINT32 count = 0;
    CheckHR(measured->GetClusterMetrics(clusters.data(), static_cast<UINT32>(clusters.size()), &count),
        "Shape the prefix before publishing its drawing layout");
    Require(count > 0, "The prefix fixture must produce real clusters");
    const auto identity = measured.Get();
    DirectWritePrefixLayouts batch(env.factory.Get(), 8);
    batch.Remember(format, text, std::move(measured));
    batch.TransferTo(prefixes);
    Require(!measured, "The paint surface takes ownership of the measured layout");
    constexpr float width = 301.25f, height = 32.5f;
    DirectWriteTextLayoutCache otherFont(env.factory.Get(), env.format.Get());
    const auto other = otherFont.Get(text, width, height, nullptr, &prefixes);
    const auto split = cache.Get(text.substr(1), width, height, nullptr, &prefixes);
    Require(other && split && other.Get() != identity && split.Get() != identity,
        "Another font and a selection split cannot take a measured segment");
    configured = false;
    const auto drawn = cache.Get(text, width, height, &configured, &prefixes);
    Require(configured && drawn.Get() == identity && cache.Get(text, width, height).Get() == identity,
        "The exact measured layout enters the regular drawing cache");
    const auto resized = cache.Get(text, width + 1, height + 1, nullptr, &prefixes);
    Require(resized && resized.Get() != identity && drawn->GetMaxWidth() == width && drawn->GetMaxHeight() == height,
        "Publication consumes the handoff once, with immutable final bounds");
    const auto reference = DrawingLayoutReference(env, format, text, width, height);
    for (float dpi : {96.f, 144.f}) {
        RendererTarget actual(env, dpi), expected(env, dpi);
        const D2D1_RECT_F clip{0, 0, 480, 80};
        const auto origin = D2D1::Point2F(-12.25f, 3.5f);
        CheckHR(actual.Paint(env, drawn.Get(), false, origin, {&clip, 1}), "Paint the measured prefix");
        CheckHR(expected.Paint(env, reference.Get(), false, origin, {&clip, 1}), "Paint the independent prefix");
        CheckRendererPictures(actual.Pixels(), expected.Pixels(), "The handoff preserves mixed-script and emoji pixels");
    }
    const auto whole = std::wstring(L"event 0123 工具执行 completed successfully ") + std::wstring(110, L'a');
    auto row = CreateDrawingTextLayout(env.factory.Get(), format, whole, 10000, 1000, &configured);
    Require(row && configured, "A short row has fully configured typography");
    std::array<DWRITE_CLUSTER_METRICS, 300> rowMetrics{};
    CheckHR(row->GetClusterMetrics(rowMetrics.data(), static_cast<UINT32>(rowMetrics.size()), &count),
        "Shape the longer mixed row before handing it off");
    const auto rowIdentity = row.Get();
    const auto initial = cache.Get(whole, width, height);
    Require(initial && !cache.FindMeasured(whole, 10000, 1000),
        "A row painted before the first handoff has no measurement hint");
    prefixes.Remember(format, whole, std::move(row));
    const auto published = cache.Get(whole, width, height, nullptr, &prefixes, LayoutUse::ExternalClip);
    Require(published.Get() == rowIdentity, "An unsplit mixed row should be drawn with the measured layout");
    Require(initial.Get() != rowIdentity && initial->GetMaxWidth() == width && initial->GetMaxHeight() == height,
        "Adopting a later measurement leaves the previously published layout unchanged");
    Require(published->GetMaxWidth() == 10000 && published->GetMaxHeight() == 1000,
        "External clipping must preserve the analyzed measurement box");
    Require(cache.FindMeasured(whole, 10000, 1000).Get() == rowIdentity &&
        !cache.FindMeasured(whole, width, height) && !otherFont.FindMeasured(whole, 10000, 1000),
        "Repeated measurement requires the same font and the original layout box");
    auto changed = whole;
    changed.back() = L'b';
    Require(!cache.FindMeasured(changed, 10000, 1000), "An edit cannot reuse stale cluster widths");
    const auto exact = cache.Get(whole, width, height);
    Require(exact && exact.Get() != rowIdentity && exact->GetMaxWidth() == width && exact->GetMaxHeight() == height,
        "A size-sensitive draw must not reuse an oversized measurement box");
    const auto wholeReference = DrawingLayoutReference(env, format, whole, width, height);
    for (float dpi : {96.f, 144.f}) {
        RendererTarget actual(env, dpi), expected(env, dpi);
        const D2D1_RECT_F clip{0, 0, width, height};
        const auto origin = D2D1::Point2F(-42.25f, 1.5f);
        CheckHR(actual.Paint(env, published.Get(), false, origin, {&clip, 1}), "Paint the unsplit row");
        CheckHR(expected.Paint(env, wholeReference.Get(), false, origin, {&clip, 1}), "Paint the size-bound row");
        CheckRendererPictures(actual.Pixels(), expected.Pixels(), "Unwrapped external clipping preserves short row pixels");
    }
    // Force three distinct measurements into the same hint bucket without
    // depending on the standard library's choice of string hash.
    std::vector<std::vector<std::wstring>> buckets(DirectWriteTextLayoutCache::MaximumEntries);
    for (size_t i = 0; i <= 2 * buckets.size(); ++i) {
        const auto key = L"row-" + std::to_wstring(i);
        auto &bucket = buckets[std::hash<std::wstring_view>{}(key) % buckets.size()];
        bucket.push_back(key);
        if (bucket.size() != 3) continue;
        // Worker handoff slots collide as well. Both complete measurements
        // must reach the UI even if their primary slots coincide twice.
        DirectWritePrefixLayouts worker(env.factory.Get(), 8), target(env.factory.Get(), 8);
        DirectWriteTextLayoutCache collision(env.factory.Get(), format);
        auto a = CreateDrawingTextLayout(env.factory.Get(), format, bucket[0], 10000, 1000);
        auto b = CreateDrawingTextLayout(env.factory.Get(), format, bucket[1], 10000, 1000);
        const auto idA = a, idB = b;
        worker.Remember(format, bucket[0], std::move(a));
        worker.Remember(format, bucket[1], std::move(b));
        worker.TransferTo(target);
        unsigned misses = 0;
        const auto draw = [&](size_t index) {
            return collision.Get(bucket[index], width, height, nullptr, &target, LayoutUse::ExternalClip, &misses);
        };
        Require(idA && idB &&
            draw(0).Get() == idA.Get() && draw(1).Get() == idB.Get() && !misses,
            "Colliding handoffs must reuse both measured layouts");
        const auto cold = draw(2);
        Require(cold && draw(2).Get() == cold.Get() && misses == 1,
            "Only a new synchronous drawing layout counts as a return-scroll miss");
        const auto publish = [&](std::wstring_view value) {
            auto layout = CreateDrawingTextLayout(env.factory.Get(), format, value, 10000, 1000);
            prefixes.Remember(format, value, std::move(layout));
            return cache.Get(value, width, height, nullptr, &prefixes, LayoutUse::ExternalClip);
        };
        const auto first = publish(bucket[0]);
        Require(!cache.FindMeasured(bucket[1], 10000, 1000), "A colliding string must not match before publication");
        const auto second = publish(bucket[1]);
        Require(first && second && first.Get() != second.Get() &&
            cache.FindMeasured(bucket[1], 10000, 1000).Get() == second.Get() &&
            cache.FindMeasured(bucket[0], 10000, 1000).Get() == first.Get(),
            "Both measurements must survive a hint collision");
        const auto third = publish(key);
        Require(third && cache.FindMeasured(bucket[0], 10000, 1000).Get() == first.Get() &&
            cache.FindMeasured(key, 10000, 1000).Get() == third.Get(),
            "A third collision must not displace the most recently used measurement hint");
        break;
    }
    // Fill all eight ways of one draw set. The last measurement survives
    // while the exact-size request reuses the first (oldest) slot.
    {
        DirectWriteTextLayoutCache crowded(env.factory.Get(), format);
        std::vector<std::vector<std::wstring>> groups(DirectWriteTextLayoutCache::MaximumEntries);
        for (size_t i = 0; ; ++i) {
            auto key = L"mixed-" + std::to_wstring(i);
            auto &group = groups[std::hash<std::wstring_view>{}(key) % groups.size()];
            group.push_back(std::move(key));
            if (group.size() != 10) continue;
            for (size_t j = 0; j < 7; ++j)
                crowded.Get(group[j], width, height);
            const auto &value = group[7];
            const auto publish = [&] {
                prefixes.Remember(format, value, CreateDrawingTextLayout(env.factory.Get(), format, value, 10000, 1000));
                return crowded.Get(value, width, height, nullptr, &prefixes, LayoutUse::ExternalClip);
            };
            const auto external = publish();
            Require(external && publish().Get() == external.Get(),
                "A repeated handoff must reuse the first matching measurement");
            const auto bounded = crowded.Get(value, width, height);
            Require(external && bounded && external.Get() != bounded.Get() &&
                publish().Get() == external.Get() && crowded.Get(value, width, height).Get() == bounded.Get(),
                "A fresh measurement must not evict the exact copy or duplicate an existing measurement");
            // Make both copies older than the other six slots. A measurement
            // hit has no new prefix to hand off when the exact slot is first.
            for (size_t j = 1; j < 7; ++j)
                crowded.Get(group[j], width, height);
            Require(crowded.FindMeasured(value, 10000, 1000).Get() == external.Get(),
                "The measured entry must still be available before eviction");
            crowded.Get(value, width, height, nullptr, &prefixes, LayoutUse::ExternalClip);
            crowded.Get(group[8], width, height);
            Require(crowded.FindMeasured(value, 10000, 1000).Get() == external.Get(),
                "A measurement hit must refresh the measured slot even when drawing hits the exact copy");
            // Replace the newest hint's layout with an ordinary draw, then
            // publish another measurement. The older layout is still live.
            DirectWriteTextLayoutCache eviction(env.factory.Get(), format);
            const auto handoff = [&](size_t index) {
                const auto &text = group[index];
                prefixes.Remember(format, text, CreateDrawingTextLayout(env.factory.Get(), format, text, 10000, 1000));
                return eviction.Get(text, width, height, nullptr, &prefixes, LayoutUse::ExternalClip);
            };
            const auto kept = handoff(0);
            handoff(1);
            for (size_t j = 2; j < 8; ++j)
                eviction.Get(group[j], width, height);
            eviction.Get(group[0], width, height, nullptr, nullptr, LayoutUse::ExternalClip);
            eviction.Get(group[8], width, height);
            handoff(9);
            Require(kept && eviction.FindMeasured(group[0], 10000, 1000).Get() == kept.Get(),
                "An evicted measurement hint must not displace a live layout");
            break;
        }
    }
    const std::wstring oversized(301, L'字');
    auto large = CreateDrawingTextLayout(env.factory.Get(), format, oversized, 10000, 1000);
    prefixes.Remember(format, oversized, std::move(large));
    Require(large && cache.Get(oversized, width, height, nullptr, &prefixes).Get() != large.Get(),
        "Segments beyond the prefix limit bypass the temporary storage");
    for (unsigned i = 0; i < 40; ++i)
        cache.Get(std::to_wstring(i) + std::wstring(3000, L'x'), width, height);
    Require(!cache.FindMeasured(whole, 10000, 1000), "Measurement hints must not retain evicted layouts");
}

void CheckColorTextLayout(Environment &env) {
    // Two distinct first segments of the long JSONL fixture. Keep the same
    // emoji between unrelated digits to exercise reuse across layout objects.
    constexpr std::wstring_view samples[]{
        LR"({"type":"message.part.updated","id":1424,"text":"工具执行结果 中文 😀 result 1786356942)",
        LR"({"type":"message.part.updated","id":1648,"text":"工具执行结果 中文 😀 result 1268699731)",
        L"abc 😀😀😀 中文 😀 😀 end",
        L"e\u0301 😀 👩🏽‍💻 👨‍👩‍👧‍👦 🇨🇳 1️⃣ A\u0308"};
    for (const float dpi : {96.f, 144.f}) {
        RendererTarget actual(env, dpi), expected(env, dpi);
        ComPtr<IDWriteTextFormat> format;
        CheckHR(env.factory->CreateTextFormat(dpi == 96 ? L"Consolas" : L"Segoe UI", nullptr,
            DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL,
            dpi == 96 ? 14.f : 22.f, L"en-US", &format), "Mixed colour text font");
        CheckHR(format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP), "Unwrapped colour text");
        PaintGlyphCache glyphs;
        bool verifiedReuse = false;
        bool verifiedCrossLayout = false;
        for (const auto text : samples) {
            auto layout = CreateDrawingTextLayout(env.factory.Get(), format.Get(), text, 1200, 48);
            Require(!!layout, "Production colour layout");
            const auto reference = DrawingLayoutReference(env, format.Get(), text, 1200, 48);
            float x{}, y{};
            DWRITE_HIT_TEST_METRICS hit{};
            CheckHR(reference->HitTestTextPosition(static_cast<UINT32>(text.find(L"😀")), FALSE, &x, &y, &hit),
                "Locate the first emoji for a partial clip");
            for (bool clipped : {false, true}) {
                const auto colour = D2D1::ColorF(clipped ? 0x215ACE : 0x151515);
                actual.brush->SetColor(colour);
                expected.brush->SetColor(colour);
                auto origin = clipped ? D2D1::Point2F(2.25f - x, -2.5f) : D2D1::Point2F(4.25f, 3.5f);
                const float scale = dpi / 96.f;
                // The clip is in DIPs but the WIC bitmap is in pixels. Pan by
                // whole pixels to preserve the original subpixel alignment.
                if (!clipped && (origin.x + hit.left + hit.width) * scale > RendererTarget::width)
                    origin.x -= std::round(hit.left * scale) / scale;
                const D2D1_RECT_F clip{clipped ? 6.f : 0.f, 0, clipped ? 250.f : 800.f, 60};
                constexpr auto options = D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT;
                const auto hitsBefore = glyphs.hits;
                const auto previous = glyphs.entries;
                glyphs.lastLookup = {};
                actual.target->BeginDraw();
                actual.target->Clear(D2D1::ColorF(D2D1::ColorF::White));
                actual.target->PushAxisAlignedClip(clip, D2D1_ANTIALIAS_MODE_ALIASED);
                const auto drawn = DrawColorTextLayout(env.factory.Get(), actual.target.Get(), layout.Get(),
                    origin, actual.brush.Get(), options, glyphs);
                actual.target->PopAxisAlignedClip();
                CheckHR(actual.target->EndDraw(), "Finish colour text raster");
                CheckHR(drawn, "Draw colour text through the production path");
                // These two layouts each contain one emoji. An old slot can
                // survive a different fallback face or a draw with no lookup.
                const auto &key = glyphs.lastLookup;
                if (key.face && ((text == samples[0] && clipped) || (text == samples[1] && !clipped))) {
                    const auto &prior = previous[key.glyph % previous.size()];
                    if (key.face.Get() == prior.face.Get() && key.glyph == prior.glyph &&
                        key.level == prior.level && key.em == prior.em) {
                        Require(glyphs.hits > hitsBefore, "An actual lookup of a certified emoji must hit its cache entry");
                        if (clipped) verifiedReuse = true;
                        else verifiedCrossLayout = true;
                    }
                }
                CheckHR(expected.Paint(env, reference.Get(), false, origin, {&clip, 1}, options),
                    "Draw independent system colour text");
                const auto pixels = expected.Pixels();
                if (!clipped) {
                    const float left = origin.x + hit.left, top = origin.y + hit.top;
                    const float right = left + hit.width, bottom = top + hit.height;
                    Require(left >= clip.left && top >= clip.top && right <= clip.right && bottom <= clip.bottom &&
                        right * scale <= RendererTarget::width && bottom * scale <= RendererTarget::height,
                        "The entire first emoji must fit inside the clip and bitmap");
                    size_t ink = 0;
                    for (UINT py = static_cast<UINT>(std::ceil(top * scale)); py < std::floor(bottom * scale); ++py)
                        for (UINT px = static_cast<UINT>(std::ceil(left * scale)); px < std::floor(right * scale); ++px) {
                            const auto at = py * RendererTarget::stride + px * 4;
                            if (pixels[at] < 250 || pixels[at + 1] < 250 || pixels[at + 2] < 250) ++ink;
                        }
                    Require(ink > 20, "The reference bitmap contains visible emoji pixels");
                }
                CheckRendererPictures(actual.Pixels(), pixels,
                    clipped ? "Clipped colour text at a negative offset" : "Mixed JSONL and emoji colour text");
                if (text == samples[0] && clipped) {
                    PaintGlyphCache unavailable;
                    unavailable.failRendererConstruction = true;
                    actual.target->BeginDraw();
                    actual.target->Clear(D2D1::ColorF(D2D1::ColorF::White));
                    actual.target->PushAxisAlignedClip(clip, D2D1_ANTIALIAS_MODE_ALIASED);
                    const auto fallback = DrawColorTextLayout(env.factory.Get(), actual.target.Get(), layout.Get(),
                        origin, actual.brush.Get(), options, unavailable);
                    actual.target->PopAxisAlignedClip();
                    CheckHR(actual.target->EndDraw(), "Finish renderer allocation fallback");
                    CheckHR(fallback, "Failure before the first callback must use system drawing");
                    CheckRendererPictures(actual.Pixels(), expected.Pixels(), "Renderer allocation fallback preserves clipping");
                }
            }
        }
        std::cout << "Colour glyphs at " << dpi << " DPI: " <<
            (verifiedCrossLayout ? "cache hits verified within and across layouts" :
                verifiedReuse ? "same-layout hit verified" : "fallback pixels only, no certified single emoji") << "\n";
    }
}

void CheckDrawingLayoutCache(Environment &env) {
    CheckColorTextLayout(env);
    {
        auto format = env.format;
        DirectWriteTextWidthCache cache(env.factory.Get(), format.Get());
        for (const auto text : {L"", L"1", L"99", L"100", L"1234567890", L"00001", L" 42 ", L"中文 🙂", L"e\u0301 עברית",
            L"This is longer than the short-label cache admission limit"}) {
            const auto reference = DrawingLayoutReference(env, format.Get(), text, 10000, 1000);
            DWRITE_TEXT_METRICS expected{};
            CheckHR(reference->GetMetrics(&expected), "Independent width query");
            Require(cache.Get(text) == expected.widthIncludingTrailingWhitespace && cache.Get(text) == expected.widthIncludingTrailingWhitespace,
                "Numeric, trailing-space, Unicode and oversized width queries preserve exact geometry");
        }
        for (unsigned int i = 0; i < 2048; ++i) {
            const auto number = std::to_wstring(i);
            const auto reference = DrawingLayoutReference(env, format.Get(), number, 10000, 1000);
            DWRITE_TEXT_METRICS expected{};
            CheckHR(reference->GetMetrics(&expected), "Width collision oracle");
            Require(cache.Get(number) == expected.widthIncludingTrailingWhitespace,
                "Eviction and hash collisions never return another label's width");
        }
    }
    bool cacheable = true;
    Require(!CreateDrawingTextLayout(env.factory.Get(), env.format.Get(), L"failure", -1, 40, &cacheable) && !cacheable,
        "Creation failures explicitly refuse cache admission");
    Require(CreateDrawingTextLayout(env.factory.Get(), env.format.Get(), L"valid", 200, 40, &cacheable) && cacheable,
        "Only a fully configured layout is eligible for reuse");
    constexpr std::wstring_view text = L"office AV 012 中文日本語 e\u0301 🙂 אבג مرحبا";
    ComPtr<IDWriteTextLayout> held;
    for (const float size : {14.f, 28.f}) {
        ComPtr<IDWriteTextFormat> format;
        CheckHR(env.factory->CreateTextFormat(L"Consolas", nullptr, DWRITE_FONT_WEIGHT_NORMAL,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, size, L"en-US", &format), "Cache font fixture");
        CheckHR(format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP), "Cache uses ordinary unwrapped fragments");
        CheckMeasuredPrefixLayout(env, format.Get());
        DirectWriteTextLayoutCache cache(env.factory.Get(), format.Get());
        DirectWriteTextWidthCache widths(env.factory.Get(), format.Get());
        const auto widthReference = DrawingLayoutReference(env, format.Get(), text, 10000, 1000);
        DWRITE_TEXT_METRICS widthMetrics{};
        CheckHR(widthReference->GetMetrics(&widthMetrics), "New font width oracle");
        Require(widths.Get(text) == widthMetrics.widthIncludingTrailingWhitespace,
            "A realised font owns its own width measurements");
        auto layout = cache.Get(text, 600, 50);
        Require(layout && layout.Get() == cache.Get(text, 600, 50).Get(), "Identical draws reuse the actual layout object");
        held = layout;
        auto narrow = cache.Get(text, 160, 50);
        auto shortBox = cache.Get(text, 600, 30);
        Require(narrow && shortBox && narrow.Get() != layout.Get() && shortBox.Get() != layout.Get(),
            "Both width and height participate in layout identity");
        Near(narrow->GetMaxWidth(), 160, "Width-specific layout retained");
        Near(shortBox->GetMaxHeight(), 30, "Height-specific layout retained");
        const auto reference = DrawingLayoutReference(env, format.Get(), text, 600, 50);
        for (const float dpi : {96.f, 144.f, 288.f})
        for (const auto quality : {D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE, D2D1_TEXT_ANTIALIAS_MODE_CLEARTYPE}) {
            RendererTarget actual(env, dpi), expected(env, dpi);
            actual.target->SetTextAntialiasMode(quality);
            expected.target->SetTextAntialiasMode(quality);
            for (const auto origin : {D2D1::Point2F(4, 4), D2D1::Point2F(-23, -7.5f)})
            for (const auto color : {D2D1::ColorF::Black, D2D1::ColorF::Red}) {
                actual.brush->SetColor(D2D1::ColorF(color));
                expected.brush->SetColor(D2D1::ColorF(color));
                const D2D1_RECT_F clip{0, 0, 230, 60};
                CheckHR(actual.Paint(env, cache.Get(text, 600, 50).Get(), false, origin, {&clip, 1}), "Paint retained layout");
                CheckHR(expected.Paint(env, reference.Get(), false, origin, {&clip, 1}), "Paint independent layout");
                CheckRendererPictures(actual.Pixels(), expected.Pixels(), "Cached text matches at changed origins, brushes, clips, DPI and quality");
            }
        }
        auto edit = cache.Get(L"changed 中文", 600, 50);
        Require(edit && edit.Get() != layout.Get(), "An edited fragment cannot reuse old text");
        RendererTarget edited(env), stale(env);
        const D2D1_RECT_F clip{0, 0, 600, 100};
        CheckHR(edited.Paint(env, edit.Get(), false, {4, 4}, {&clip, 1}), "Paint changed text");
        CheckHR(stale.Paint(env, layout.Get(), false, {4, 4}, {&clip, 1}), "Paint stale text negative control");
        Require(DifferentPixels(edited.Pixels(), stale.Pixels()) > 100, "The raster oracle detects stale text reuse");
        for (float x : {-10.f, 10.f, 80.f, 400.f}) {
            BOOL actualTrailing = FALSE, actualInside = FALSE, expectedTrailing = FALSE, expectedInside = FALSE;
            DWRITE_HIT_TEST_METRICS actual{}, expected{};
            CheckHR(layout->HitTestPoint(x, 10, &actualTrailing, &actualInside, &actual), "Retained layout hit geometry");
            CheckHR(reference->HitTestPoint(x, 10, &expectedTrailing, &expectedInside, &expected), "Independent layout hit geometry");
            Require(actual.textPosition == expected.textPosition && actual.length == expected.length &&
                actualTrailing == expectedTrailing && actualInside == expectedInside, "Reuse preserves logical hit and cluster boundaries");
            Near(actual.left, expected.left, "Reuse preserves glyph location");
        }

        for (size_t i = 0; i < 2000; ++i) {
            const auto unique = std::to_wstring(i) + L" 中文 cache pressure";
            auto value = cache.Get(unique, 600, 50);
            Require(value && cache.Size() <= DirectWriteTextLayoutCache::MaximumEntries &&
                cache.TextUnits() <= DirectWriteTextLayoutCache::MaximumTextUnits, "Distinct fragments cannot grow retention without bounds");
            Require(value.Get() == cache.Get(unique, 600, 50).Get(), "Pressure does not prevent immediate reuse");
            if (i % 257 == 0) {
                const auto independent = DrawingLayoutReference(env, format.Get(), unique, 600, 50);
                CheckHR(edited.Paint(env, value.Get(), false, {4, 4}, {&clip, 1}), "Paint fragment under cache pressure");
                CheckHR(stale.Paint(env, independent.Get(), false, {4, 4}, {&clip, 1}), "Paint independent pressure reference");
                CheckRendererPictures(edited.Pixels(), stale.Pixels(), "Eviction and hash collisions preserve the requested text");
            }
        }
        for (size_t i = 0; i < DirectWriteTextLayoutCache::MaximumTextUnits / 3000 + 16; ++i) {
            const auto unique = std::wstring(3000, static_cast<wchar_t>(L'一' + i));
            Require(static_cast<bool>(cache.Get(unique, 600, 50)), "Large admitted fragment");
            Require(cache.TextUnits() <= DirectWriteTextLayoutCache::MaximumTextUnits, "Text budget evicts before reaching the object limit");
        }
        const auto boundary = std::wstring(DirectWriteTextLayoutCache::MaximumEntryUnits, L'a');
        const auto admitted = cache.Get(boundary, 600, 50);
        Require(admitted && cache.Get(boundary, 600, 50).Get() == admitted.Get(), "The maximum admitted fragment is reusable");
        const size_t count = cache.Size(), units = cache.TextUnits();
        const auto oversized = std::wstring(DirectWriteTextLayoutCache::MaximumEntryUnits + 1, L'字');
        const auto first = cache.Get(oversized, 600, 50);
        Require(first && cache.Get(oversized, 600, 50).Get() != first.Get(), "Oversized fragments use uncached layout");
        Require(cache.Size() == count && cache.TextUnits() == units, "Bypass preserves useful cached fragments");
        Require(!cache.Get(L"failed", -1, 50), "Invalid layout creation fails normally");
        Require(cache.Size() == count && cache.TextUnits() == units, "Failed creation leaves no poisoned slot");
        Require(static_cast<bool>(cache.Get(L"failed", 600, 50)), "Valid retry succeeds");
    }
    DWRITE_TEXT_METRICS metrics{};
    CheckHR(held->GetMetrics(&metrics), "An in-use layout remains valid after its cache is destroyed");
    Require(metrics.width > 10, "Surviving reference has real geometry");
    std::cout << "PASS: bounded drawing-layout reuse, eviction and independent glyph pixels.\n";
}
