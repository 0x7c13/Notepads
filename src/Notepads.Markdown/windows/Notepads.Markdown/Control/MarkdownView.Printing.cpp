// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE file in the project root for license information.
// ---------------------------------------------------------------------------------------------
#include "pch.h"
#include "Control/MarkdownView.h"
#include "Control/PrintPagination.h"
#include <robuffer.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <cstring>
#include <ranges>

namespace winrt::Notepads::Markdown::implementation
{
    using namespace ::Notepads::Markdown::Native;

    namespace
    {
        constexpr float OmissionHeight = 16.0f;

        bool NoteOverflows(PreviewFrame const &child, double padding, double height) noexcept
        {
            return child.totalHeight + 2 * padding > height + 0.01;
        }

        double ChoosePageEnd(PreviewFrame const &frame, double top, double end, bool keepBlocks)
        {
            auto const &nav = *frame.navigation;
            for (auto const &visual : frame.Blocks())
            {
                const auto start = visual.block.y;
                if (start >= end || end >= start + visual.measuredHeight)
                    continue;
                // At a permanent truncation there is no next page for a
                // deferred block. Keep as many complete lines as will fit.
                if (keepBlocks && start > top + 1 && visual.measuredHeight <= end - top)
                    return start;
                if (keepBlocks && !visual.rowHeights.empty())
                {
                    float rowOffset = 0;
                    auto cut = top;
                    for (auto height : visual.rowHeights)
                    {
                        rowOffset += height;
                        const auto edge = start + rowOffset;
                        if (edge > end)
                            break;
                        // A spanning HTML cell can carry one line through a row boundary.
                        if (edge > top + 1 && std::ranges::none_of(nav.VisibleLines(edge, edge), [&](auto index)
                            {
                                const auto &line = nav.Line(index);
                                return line.y < edge && edge < line.y + line.height;
                            }))
                            cut = edge;
                    }
                    if (cut > top + 1)
                        return cut;
                }
            }
            // Split at a line when the paper has no safe whole-block or table-row boundary.
            auto candidate = end;
            for (const auto index : nav.VisibleLines(top, end) | std::views::reverse)
            {
                const auto &line = nav.Line(index);
                if (line.y < candidate && candidate < line.y + line.height)
                    candidate = line.y;
            }
            // A nested truncation can have no room even for its first
            // line. Let the parent retain its earlier content in that case.
            return !keepBlocks || candidate > top + 1 ? candidate : end;
        }

        // Find the first change to the printed prefix. An asset starting at
        // the cut is free to change height without invalidating earlier pages.
        std::optional<double> ChangedPrintTop(ReadingNavigationIndex const &before,
                                              ReadingNavigationIndex const &after, double y)
        {
            const auto oldLines = before.VisibleLines(-std::numeric_limits<double>::max(), y);
            const auto newLines = after.VisibleLines(-std::numeric_limits<double>::max(), y);
            const auto mismatch = std::ranges::mismatch(oldLines, newLines, [&](auto a, auto b)
            {
                const auto &left = before.Line(a);
                const auto &right = after.Line(b);
                return left.block == right.block && left.text.start == right.text.start &&
                    left.text.end == right.text.end && left.x == right.x && left.width == right.width &&
                    left.y == right.y && left.height == right.height;
            });
            if (mismatch.in1 == oldLines.end() && mismatch.in2 == newLines.end())
                return std::nullopt;
            const auto oldTop = mismatch.in1 == oldLines.end() ? y : before.VisibleLineTop(before.Line(*mismatch.in1));
            const auto newTop = mismatch.in2 == newLines.end() ? y : after.VisibleLineTop(after.Line(*mismatch.in2));
            return std::max(0.0, std::min(oldTop, newTop));
        }

        D2D1_RECT_F IntersectPrintClip(D2D1_RECT_F const &clip, Windows::Foundation::Rect const &bounds)
        {
            return D2D1::RectF(std::max(clip.left, bounds.X), std::max(clip.top, bounds.Y),
                std::min(clip.right, bounds.X + bounds.Width), std::min(clip.bottom, bounds.Y + bounds.Height));
        }

        bool Nonempty(D2D1_RECT_F const &clip) noexcept
        {
            return clip.left < clip.right && clip.top < clip.bottom;
        }

        struct PrintClip
        {
            ID2D1DeviceContext *context;
            PrintClip(ID2D1DeviceContext *value, D2D1_RECT_F const &bounds) : context(value)
            { context->PushAxisAlignedClip(bounds, D2D1_ANTIALIAS_MODE_ALIASED); }
            ~PrintClip() { context->PopAxisAlignedClip(); }
        };
    }

    void MarkdownView::ConfigureForPrinting()
    {
        CheckUiThread();
        if (_documentAccepted || _loaded)
            throw hresult_illegal_method_call();
        _printLayout = true;
    }

    bool MarkdownView::PreparePrintViewport(double top, double height)
    {
        CheckUiThread();
        if (!_printLayout || !std::isfinite(top) || top < 0 || !std::isfinite(height) || height <= 0 ||
            !std::isfinite(top + height))
            throw hresult_invalid_argument();
        auto const frame = _presented.frame;
        if (!_previewScroll || !frame || !frame->navigation || !_d2dDevice ||
            !CurrentViewportFrame(*frame, _presented.geometry))
            return false;
        if (top >= frame->totalHeight)
            return true;
        auto const width = _presented.geometry.width;
        auto const scale = _presented.geometry.scale;
        if (width <= 2 * _padding || height > frame->viewportHeight)
            throw hresult_invalid_argument();

        const auto maximum = _previewScroll.ScrollableHeight();
        const auto expectedMaximum = std::max(0.0, frame->totalHeight + 2 * _padding - frame->viewportHeight);
        if (!std::isfinite(maximum) || maximum < 0 || std::abs(maximum - expectedMaximum) * scale > 1.0)
            return false;
        const auto target = std::clamp(top + _padding, 0.0, maximum);
        const auto actual = _previewScroll.VerticalOffset();
        if (maximum > 0 && std::abs(target - actual) * scale > 0.5)
        {
            (void)TrySetVerticalScrollProgress(target / maximum);
            return false;
        }
        int64_t pixelRow{};
        double frameY{};
        if (!QuantizeViewportY(actual, scale, pixelRow, frameY) || frameY != frame->viewportY)
            return false;
        const auto limit = std::min(frame->totalHeight, top + height);
        return top >= frame->measuredTop && limit <= frame->measuredBottom;
    }

    Windows::Foundation::Collections::IVectorView<Markdown::MarkdownNoteEmbedSlot> MarkdownView::GetPrintNoteEmbeds(
        double top, double height, double &bottom)
    {
        CheckUiThread();
        bottom = top + height;
        if (!_printLayout || top < 0 || height <= 0 || !std::isfinite(bottom))
            throw hresult_invalid_argument();
        auto const &frame = _presented.frame;
        auto const &viewport = _presented.geometry;
        if (!PrintNoteBranchVisible() || !frame || !frame->navigation || !CurrentViewportFrame(*frame, viewport))
            return nullptr;

        // The root uses document coordinates like RenderPrintPage. For a
        // child the caller supplies the intersection in its own viewport.
        auto offsetY = viewport.y;
        if (!_isEmbeddedChild)
        {
            bottom = std::min(frame->totalHeight, bottom);
            if (top < bottom && bottom < frame->totalHeight)
                bottom = PrintPageEnd(top, bottom);
            offsetY += _padding - frame->viewportY;
        }
        auto slots = single_threaded_vector<Markdown::MarkdownNoteEmbedSlot>();
        if (bottom <= top)
            return slots.GetView();

        Windows::Foundation::Rect clip{static_cast<float>(viewport.x), static_cast<float>(offsetY + top),
            static_cast<float>(viewport.width), static_cast<float>(bottom - top)};
        for (auto const &slot : CollectNoteEmbeds(clip, false))
        {
            auto bounds = slot.Bounds;
            bounds.X = static_cast<float>(bounds.X - viewport.x);
            bounds.Y = static_cast<float>(bounds.Y - offsetY);
            slots.Append({slot.ObjectId, slot.Target, bounds});
        }
        return slots.GetView();
    }

    std::array<MarkdownView::PrintNote, 8> MarkdownView::PrintNotes(double originX, double originY,
                                                                  D2D1_RECT_F const &clip)
    {
        std::array<PrintNote, 8> result{};
        if (std::none_of(_noteEmbeds.begin(), _noteEmbeds.end(), [](auto const &note) { return !!note.child; }))
            return result;

        size_t count{};
        for (auto const &slot : CollectNoteEmbeds(std::nullopt, true))
        {
            auto found = std::find_if(_noteEmbeds.begin(), _noteEmbeds.end(), [&](auto const &note)
            { return note.child && note.object == slot.ObjectId &&
                note.textGeneration == _presented.frame->main->TextGeneration(); });
            if (found == _noteEmbeds.end())
                continue;
            auto bounds = slot.Bounds;
            bounds.X += static_cast<float>(originX - _presented.geometry.x - _padding);
            bounds.Y += static_cast<float>(originY - _presented.geometry.y - _padding);
            if (Nonempty(IntersectPrintClip(clip, bounds)))
                result[count++] = {winrt::get_self<MarkdownView>(found->child), bounds, slot.ObjectId};
        }
        return result;
    }

    double MarkdownView::PrintPageEnd(double top, double end, bool keepBlocks)
    {
        auto const &frame = *_presented.frame;
        auto candidate = ChoosePageEnd(frame, top, end, keepBlocks);
        if (keepBlocks && candidate != end)
            return candidate; // Preserve an already safe parent block, row or line boundary.

        const auto clip = D2D1::RectF(0, static_cast<float>(top),
            static_cast<float>(_presented.geometry.width), static_cast<float>(end));
        auto notes = PrintNotes(_padding, frame.viewportY, clip);
        for (auto &note : notes)
            if (note.child && (!note.child->_presented.frame || !note.child->_presented.frame->navigation ||
                !note.child->CurrentViewportFrame(*note.child->_presented.frame, note.child->_presented.geometry)))
                note = {}; // Resource readiness will wait for this child's current frame.
        if (std::ranges::none_of(notes, [end](auto const &note)
            { return note.child && note.bounds.Y < end && end < note.bounds.Y + note.bounds.Height; }))
            return candidate;

        // For a permanent cut inside an embed, refine the opaque parent
        // line against the nested text even if that line starts below top.
        candidate = end;

        while (true)
        {
            const auto previous = candidate;
            for (auto const &note : notes)
            {
                if (!note.child || candidate <= note.bounds.Y || candidate >= note.bounds.Y + note.bounds.Height)
                    continue;
                auto const &child = *note.child->_presented.frame;
                bool keepChildBlocks = keepBlocks;
                if (NoteOverflows(child, note.child->_padding, note.bounds.Height))
                {
                    // Keep the omission mark together when the paper can fit it.
                    const auto footer = note.bounds.Y + note.bounds.Height - OmissionHeight;
                    if (top >= footer)
                        continue;
                    // Refining the cut can take several passes. The original
                    // page limit determines whether a block can move forward.
                    if (footer > top + 1 && end >= footer)
                    {
                        candidate = std::min<double>(candidate, footer);
                        keepChildBlocks = false;
                    }
                }
                const auto offset = note.bounds.Y + note.child->_padding - child.viewportY;
                const auto childTop = std::max(0.0, top - offset);
                const auto childEnd = PrintEndInChild(candidate, offset);
                if (childTop < childEnd && childEnd < child.totalHeight)
                {
                    const auto childCut = note.child->PrintPageEnd(childTop, childEnd, keepChildBlocks);
                    if (childCut <= childTop)
                    {
                        // With no earlier content on this page, retain the
                        // footer cut and show the oversized object's prefix.
                        if (!keepBlocks || note.bounds.Y > top + 1)
                            candidate = std::min<double>(candidate, note.bounds.Y);
                    }
                    else if (childCut < childEnd)
                        candidate = std::min(candidate, offset + childCut);
                }
            }
            // A sibling table cell can use different line heights. Only the
            // parent's opaque note-object line is replaced by its child's lines.
            auto const &objects = frame.descriptors->objects;
            for (const auto index : frame.navigation->VisibleLines(top, candidate) | std::views::reverse)
            {
                auto const &line = frame.navigation->Line(index);
                if (!(line.y < candidate && candidate < line.y + line.height))
                    continue;
                auto object = std::lower_bound(objects.begin(), objects.end(), line.text.start,
                    [](auto const &value, auto position) { return value.text.end <= position; });
                bool noteLine{};
                for (; object != objects.end() && object->text.start < line.text.end; ++object)
                    if (object->kind == ReadingObjectKind::NoteEmbed)
                        noteLine |= std::ranges::any_of(notes, [&](auto const &note)
                            { return note.child && note.object == object->object; });
                if (!noteLine)
                    candidate = line.y;
            }
            if (candidate <= top + 1)
                return keepBlocks ? end : top; // Only pagination must make progress.
            if (candidate == previous)
                return candidate;
        }
    }

    bool MarkdownView::PrintResourcesPending(double originX, double originY, D2D1_RECT_F const &clip)
    {
        auto const &frame = _presented.frame;
        if (!frame || !frame->navigation || !CurrentViewportFrame(*frame, _presented.geometry))
            return true;
        if (PageAssetsPending(*frame, clip.top - originY + frame->viewportY,
                             clip.bottom - originY + frame->viewportY))
            return true;
        if (_readingSource->deferHighlights)
        {
            const auto selection = VisibleHighlightBlocks();
            const auto pending = _previewViewportHighlights
                ? !PreviewHighlightsCover(selection) && _previewHighlightFailed != selection
                : !_previewLegacyHighlightsAttempted || !_previewHighlightWork.expired();
            if (pending)
            {
                QueuePreviewHighlights();
                return true;
            }
        }
        for (auto const &note : PrintNotes(originX, originY, clip))
            if (note.child && note.child->PrintResourcesPending(note.bounds.X + note.child->_padding,
                    note.bounds.Y + note.child->_padding, IntersectPrintClip(clip, note.bounds)))
                return true;
        return false;
    }

    void MarkdownView::DrawPrintContent(ID2D1DeviceContext *context, double originX, double originY,
                                        D2D1_RECT_F const &clip)
    {
        PrintClip scopedClip{context, clip};
        NativeDocumentRenderer::Draw(*_presented.frame, context, static_cast<float>(originX),
            static_cast<float>(originY), 0, 0, {}, false, nullptr, false, {}, clip, nullptr, nullptr, false,
            _previewHighlights);
        for (auto const &note : PrintNotes(originX, originY, clip))
        {
            if (!note.child)
                continue;
            const auto rect = IntersectPrintClip(clip, note.bounds);
            const auto color = note.child->_presented.frame->theme.background;
            com_ptr<ID2D1SolidColorBrush> paper;
            check_hresult(context->CreateSolidColorBrush(
                D2D1::ColorF(color.R / 255.0f, color.G / 255.0f, color.B / 255.0f), paper.put()));
            context->FillRectangle(rect, paper.get());
            // A printed child cannot scroll. Distinguish a real overflow from
            // an ordinary page break using the full slot, not this page's clip.
            auto const &child = *note.child->_presented.frame;
            auto content = rect;
            if (NoteOverflows(child, note.child->_padding, note.bounds.Height))
            {
                const auto bottom = note.bounds.Y + note.bounds.Height;
                const auto limit = note.bounds.Height - OmissionHeight - note.child->_padding;
                const auto end = limit > 0 ? note.child->PrintPageEnd(0, limit, false) : 0;
                // An oversized first object alone still gets a partial preview.
                const auto visible = end > 0 ? static_cast<float>(end) : static_cast<float>(limit);
                content.bottom = std::min(content.bottom, note.bounds.Y + note.child->_padding + visible);

                // Draw the omission mark in slot coordinates so a small paper
                // clips the same mark instead of repeating it on each page.
                PrintClip markerClip{context, rect};
                const auto ink = child.theme.foreground;
                paper->SetColor(D2D1::ColorF(ink.R / 255.0f, ink.G / 255.0f, ink.B / 255.0f));
                const auto center = note.bounds.X + note.bounds.Width / 2;
                const auto step = std::min(6.0f, note.bounds.Width / 4);
                for (int i = -1; i <= 1; ++i)
                    context->FillEllipse(D2D1::Ellipse(D2D1::Point2F(center + i * step, bottom - OmissionHeight / 2),
                        1.6f, 1.6f), paper.get());
            }
            if (Nonempty(content))
                note.child->DrawPrintContent(context, note.bounds.X + note.child->_padding,
                                             note.bounds.Y + note.child->_padding, content);
        }
    }

    Windows::UI::Xaml::Media::Imaging::WriteableBitmap MarkdownView::RenderPrintPage(
        double top, double height, double &nextTop)
    {
        nextTop = top;
        if (!PreparePrintViewport(top, height))
            return nullptr;

        _printRestartTop = 0;
        auto const frame = _presented.frame;
        if (top == 0)
            _printBoundary.reset();
        const auto documentHeight = frame->totalHeight;
        const auto limit = std::min(documentHeight, top + height);
        const auto bottom = limit == documentHeight || limit <= top ? limit : PrintPageEnd(top, limit);
        const auto width = _presented.geometry.width;
        const auto pageHeight = bottom - top;
        const auto originY = frame->viewportY - top;
        const auto clip = D2D1::RectF(0, 0, static_cast<float>(width), static_cast<float>(pageHeight));
        if (pageHeight > 0 && PrintResourcesPending(_padding, originY, clip))
            return nullptr;

        if (_printBoundary && _printBoundary != frame->navigation)
        {
            if (const auto changedTop = ChangedPrintTop(*_printBoundary, *frame->navigation, top))
            {
                _printRestartTop = *changedTop;
                nextTop = -2;
                return nullptr;
            }
        }
        if (top >= documentHeight)
        {
            nextTop = -1;
            return nullptr;
        }

        try
        {
            // Up to 192 dpi for ordinary paper, independent of the monitor scale.
            const auto scale = static_cast<float>(std::min({2.0, 4096.0 / width, 4096.0 / pageHeight,
                std::sqrt(4'000'000.0 / (width * pageHeight))}));
            const auto pixelWidth = static_cast<uint32_t>(std::ceil(width * scale));
            const auto pixelHeight = static_cast<uint32_t>(std::ceil(pageHeight * scale));
            const auto pixels = D2D1::SizeU(pixelWidth, pixelHeight);
            const auto format = D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED);
            const auto dpi = 96 * scale;
            com_ptr<ID2D1DeviceContext> context;
            check_hresult(_d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, context.put()));
            com_ptr<ID2D1Bitmap1> target;
            check_hresult(context->CreateBitmap(pixels, nullptr, 0,
                D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET, format, dpi, dpi), target.put()));
            context->SetTarget(target.get());
            context->SetDpi(dpi, dpi);
            context->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            context->BeginDraw();
            context->Clear(D2D1::ColorF(D2D1::ColorF::White));
            DrawPrintContent(context.get(), _padding, originY, clip);
            check_hresult(context->EndDraw());
            context->SetTarget(nullptr);

            com_ptr<ID2D1Bitmap1> readback;
            check_hresult(context->CreateBitmap(pixels, nullptr, 0,
                D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_CPU_READ | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
                                        format, dpi, dpi), readback.put()));
            check_hresult(readback->CopyFromBitmap(nullptr, target.get(), nullptr));
            Windows::UI::Xaml::Media::Imaging::WriteableBitmap result(
                static_cast<int32_t>(pixelWidth), static_cast<int32_t>(pixelHeight));
            auto access = result.PixelBuffer().as<::Windows::Storage::Streams::IBufferByteAccess>();
            uint8_t *buffer{};
            check_hresult(access->Buffer(&buffer));
            D2D1_MAPPED_RECT mapped{};
            check_hresult(readback->Map(D2D1_MAP_OPTIONS_READ, &mapped));
            const auto rowBytes = static_cast<size_t>(pixelWidth) * 4;
            for (uint32_t row = 0; row < pixelHeight; ++row)
                std::memcpy(buffer + row * rowBytes, mapped.bits + static_cast<size_t>(row) * mapped.pitch, rowBytes);
            check_hresult(readback->Unmap());
            result.Invalidate();
            _printDeviceRetry = false;
            _printBoundary = frame->navigation;
            nextTop = bottom;
            return result;
        }
        catch (hresult_error const &error)
        {
            const auto code = error.code().value;
            const bool deviceFailure = code == D2DERR_RECREATE_TARGET || code == DXGI_ERROR_DEVICE_REMOVED ||
                code == DXGI_ERROR_DEVICE_RESET || code == DXGI_ERROR_DEVICE_HUNG || code == DXGI_ERROR_DRIVER_INTERNAL_ERROR ||
                (_d3dDevice && FAILED(_d3dDevice->GetDeviceRemovedReason()));
            if (_printDeviceRetry || !deviceFailure)
                throw;
            _printDeviceRetry = true;
            ReleaseGraphics();
            StartPreviewLayout();
            return nullptr;
        }
    }
}
