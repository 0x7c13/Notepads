// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE file in the project root for license information.
// ---------------------------------------------------------------------------------------------
#pragma once
#include <array>
#include <bit>
#include <cmath>
#include <d2d1_3.h>
#include <dwrite_3.h>
#include <winrt/base.h>

namespace Notepads::Markdown::Native
{
    // Synchronous visitor for undecorated, horizontal paragraphs. Keep the original
    // shaped layout (including bidi and fallback), but submit only visible ink to D2D.
    class VisibleTextRenderer final : public IDWriteTextRenderer
    {
        // A layout may outlive the drawing device. Use a stateless, module-
        // lifetime marker so the cached range never retains a device brush.
        struct SelectionMarker final : IUnknown
        {
            HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void **output) noexcept override
            {
                if (!output) return E_POINTER;
                *output = nullptr;
                if (iid != __uuidof(IUnknown)) return E_NOINTERFACE;
                *output = static_cast<IUnknown *>(this);
                AddRef();
                return S_OK;
            }
            ULONG STDMETHODCALLTYPE AddRef() noexcept override { return 1; }
            ULONG STDMETHODCALLTYPE Release() noexcept override { return 1; }
        };

        winrt::com_ptr<ID2D1DeviceContext7> _context;
        ID2D1Brush *_brush{};
        ID2D1Brush *_selection{};
        DWRITE_MATRIX _transform{};
        float _scale{};
        double _top{}, _bottom{};

        // Latin text and fallback glyphs can alternate on every field. Keep
        // the common faces alive only for this synchronous layout draw.
        struct FaceBounds
        {
            winrt::com_ptr<IDWriteFontFace> face;
            winrt::com_ptr<IDWritePaintReader> paint;
            double above{}, below{};
            std::array<UINT32, 2> verifiedGlyphs{UINT32_MAX, UINT32_MAX};

            // A color paint tree can extend beyond the outline bounds. Only
            // skip it if the font supplies a mandatory clip inside those bounds.
            bool ContainsColorGlyphs(DWRITE_GLYPH_RUN const &run) noexcept
            {
                for (UINT32 i = 0; i < run.glyphCount; ++i)
                {
                    auto const glyph = run.glyphIndices[i];
                    if (glyph == verifiedGlyphs[0] || glyph == verifiedGlyphs[1])
                        continue;
                    DWRITE_PAINT_ELEMENT root{};
                    D2D_RECT_F clip{};
                    if (FAILED(paint->SetCurrentGlyph(glyph, &root, &clip)) ||
                        !(clip.left < clip.right && clip.top < clip.bottom &&
                          clip.top >= -above && clip.bottom <= below))
                        return false;
                    verifiedGlyphs[1] = verifiedGlyphs[0];
                    verifiedGlyphs[0] = glyph;
                }
                return true;
            }
        };
        std::array<FaceBounds, 8> _faces{};
        size_t _nextFace{};

        FaceBounds &BoundsFor(IDWriteFontFace *face) noexcept
        {
            for (auto &bounds : _faces)
                if (bounds.face.get() == face)
                    return bounds;

            // Creating a paint reader is much more expensive than reading
            // outline metrics. Prefer evicting an ordinary fallback face.
            for (size_t i = 0; i < _faces.size() && _faces[_nextFace].paint; ++i)
                _nextFace = (_nextFace + 1) % _faces.size();
            auto &bounds = _faces[_nextFace];
            _nextFace = (_nextFace + 1) % _faces.size();
            bounds = {};
            bounds.face.copy_from(face);
            winrt::com_ptr<IDWriteFontFace2> font;
            if (FAILED(face->QueryInterface(__uuidof(IDWriteFontFace2), font.put_void())))
                return bounds;
            if (font->IsColorFont())
            {
                // Bitmap and SVG layers need their own bounds. Older DirectWrite
                // versions without paint readers keep the full drawing path.
                winrt::com_ptr<IDWriteFontFace7> color;
                if (FAILED(face->QueryInterface(__uuidof(IDWriteFontFace7), color.put_void())))
                    return bounds;
                constexpr UINT32 outlines = DWRITE_GLYPH_IMAGE_FORMATS_TRUETYPE | DWRITE_GLYPH_IMAGE_FORMATS_CFF |
                    DWRITE_GLYPH_IMAGE_FORMATS_COLR | DWRITE_GLYPH_IMAGE_FORMATS_COLR_PAINT_TREE;
                auto const format = DWRITE_GLYPH_IMAGE_FORMATS_COLR_PAINT_TREE;
                auto const level = color->GetPaintFeatureLevel(format);
                if ((color->GetGlyphImageFormats() & ~outlines) || level == DWRITE_PAINT_FEATURE_LEVEL_NONE ||
                    FAILED(color->CreatePaintReader(format, level, bounds.paint.put())))
                    return bounds;
            }
            DWRITE_FONT_METRICS1 metrics{};
            font->GetMetrics(&metrics);
            if (metrics.designUnitsPerEm && metrics.glyphBoxTop > 0 && metrics.glyphBoxBottom < 0)
            {
                bounds.above = double(metrics.glyphBoxTop) / metrics.designUnitsPerEm;
                bounds.below = -double(metrics.glyphBoxBottom) / metrics.designUnitsPerEm;
            }
            return bounds;
        }

      public:
        bool Prepare(ID2D1DeviceContext *context, D2D1_RECT_F clip, double margin)
        {
            float dpiX{}, dpiY{};
            context->GetDpi(&dpiX, &dpiY);
            if (dpiX != dpiY || FAILED(context->QueryInterface(__uuidof(ID2D1DeviceContext7), _context.put_void())))
                return false;
            _scale = dpiY / 96;
            _top = clip.top - margin;
            _bottom = clip.bottom + margin;
            D2D1_MATRIX_3X2_F transform{};
            context->GetTransform(&transform);
            _transform = std::bit_cast<DWRITE_MATRIX>(transform);
            return true;
        }

        // The only effect on a plain layout is one contiguous selection. Changing
        // even an identical effect makes DirectWrite rebuild every line. When
        // visiting glyphs, the effect just marks the range. Always paint with
        // this frame's brush, even after a device or selection color change.
        void SetSelection(IDWriteTextLayout *layout, UINT32 length, DWRITE_TEXT_RANGE selection, ID2D1Brush *brush)
        {
            _selection = brush;
            DWRITE_TEXT_RANGE previous{};
            winrt::com_ptr<IUnknown> effect;
            winrt::check_hresult(layout->GetDrawingEffect(selection.startPosition, effect.put(), &previous));
            static SelectionMarker marker;
            if (_context && effect.get() == &marker && previous.startPosition == selection.startPosition &&
                previous.length == selection.length)
                return;
            if (effect || previous.startPosition || previous.length < length)
                winrt::check_hresult(layout->SetDrawingEffect(nullptr, {0, UINT32_MAX}));
            if (selection.length)
                winrt::check_hresult(layout->SetDrawingEffect(_context ? static_cast<IUnknown *>(&marker) : brush, selection));
        }

        void Draw(IDWriteTextLayout *layout, ID2D1Brush *brush, D2D1_POINT_2F origin)
        {
            _brush = brush;
            _context->PushAxisAlignedClip(D2D1::RectF(origin.x, origin.y, origin.x + layout->GetMaxWidth(),
                origin.y + layout->GetMaxHeight()), D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            const auto status = layout->Draw(nullptr, this, origin.x, origin.y);
            _context->PopAxisAlignedClip();
            winrt::check_hresult(status);
        }
        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void **output) noexcept override
        {
            if (!output) return E_POINTER;
            *output = nullptr;
            if (iid != __uuidof(IUnknown) && iid != __uuidof(IDWritePixelSnapping) && iid != __uuidof(IDWriteTextRenderer))
                return E_NOINTERFACE;
            *output = static_cast<IDWriteTextRenderer *>(this);
            AddRef();
            return S_OK;
        }
        // IDWriteTextLayout::Draw borrows this stack visitor synchronously.
        ULONG STDMETHODCALLTYPE AddRef() noexcept override { return 1; }
        ULONG STDMETHODCALLTYPE Release() noexcept override { return 1; }
        HRESULT STDMETHODCALLTYPE IsPixelSnappingDisabled(void *, BOOL *value) noexcept override
        {
            if (!value) return E_POINTER;
            *value = FALSE;
            return S_OK;
        }
        HRESULT STDMETHODCALLTYPE GetCurrentTransform(void *, DWRITE_MATRIX *value) noexcept override
        {
            if (!value) return E_POINTER;
            *value = _transform;
            return S_OK;
        }
        HRESULT STDMETHODCALLTYPE GetPixelsPerDip(void *, FLOAT *value) noexcept override
        {
            if (!value) return E_POINTER;
            *value = _scale;
            return S_OK;
        }
        HRESULT STDMETHODCALLTYPE DrawGlyphRun(void *, FLOAT x, FLOAT y, DWRITE_MEASURING_MODE mode,
            DWRITE_GLYPH_RUN const *run, DWRITE_GLYPH_RUN_DESCRIPTION const *description, IUnknown *effect) noexcept override
        {
            if (!run || !run->fontFace) return E_POINTER;
            auto &bounds = BoundsFor(run->fontFace);
            // A line box is not an ink bound. Include combining-mark offsets;
            // unknown ink bounds always go through the real draw.
            if (bounds.above && !run->isSideways)
            {
                auto top = y - bounds.above * run->fontEmSize;
                auto bottom = y + bounds.below * run->fontEmSize;
                if (bottom < _top || top > _bottom)
                {
                    UINT32 i{};
                    if (run->glyphOffsets)
                        for (; i < run->glyphCount; ++i)
                        {
                            auto offset = run->glyphOffsets[i].ascenderOffset;
                            if (bottom - offset >= _top && top - offset <= _bottom)
                                break;
                        }
                    if ((!run->glyphOffsets || i == run->glyphCount) &&
                        (!bounds.paint || bounds.ContainsColorGlyphs(*run)))
                        return S_OK;
                }
            }
            _context->DrawGlyphRunWithColorSupport({x, y}, run, description, effect ? _selection : _brush, nullptr, 0, mode);
            return S_OK;
        }
        HRESULT STDMETHODCALLTYPE DrawUnderline(void *, FLOAT, FLOAT, DWRITE_UNDERLINE const *, IUnknown *) noexcept override { return E_UNEXPECTED; }
        HRESULT STDMETHODCALLTYPE DrawStrikethrough(void *, FLOAT, FLOAT, DWRITE_STRIKETHROUGH const *, IUnknown *) noexcept override { return E_UNEXPECTED; }
        HRESULT STDMETHODCALLTYPE DrawInlineObject(void *, FLOAT, FLOAT, IDWriteInlineObject *, BOOL, BOOL, IUnknown *) noexcept override { return E_UNEXPECTED; }
    };
}
