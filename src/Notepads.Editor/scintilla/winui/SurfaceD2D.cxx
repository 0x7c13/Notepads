// Scintilla source code edit control
/** @file SurfaceD2D.cxx
 ** Implementation of drawing to Direct2D on Windows.
 **/
// Copyright 1998-2003 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include "pch.h"

#include <cstddef>
#include <cstdlib>
#include <cstdint>
#include <cstring>
#include <cstdio>
#include <cstdarg>
#include <ctime>
#include <cmath>
#include <climits>

#include <stdexcept>
#include <utility>
#include <string>
#include <string_view>
#include <vector>
#include <map>
#include <optional>
#include <algorithm>
#include <iterator>
#include <memory>
#include <new>
#include <mutex>
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
#include <atomic>
#include <future>
#include "NativeUiTrace.h"
#endif

// Want to use std::min and std::max so don't want Windows.h version of min and max
#if !defined(NOMINMAX)
#define NOMINMAX
#endif
#undef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#undef WINVER
#define WINVER 0x0A00
#define WIN32_LEAN_AND_MEAN 1
#include <windows.h>
#include <commctrl.h>
#include <richedit.h>
#include <windowsx.h>
#include <shellscalingapi.h>

#if !defined(DISABLE_D2D)
#define USE_D2D 1
#endif

#if defined(USE_D2D)
#include <d2d1_1.h>
#include <d3d11_1.h>
#include <dwrite_1.h>
#endif

#include "ScintillaTypes.h"

#include "Debugging.h"
#include "Geometry.h"
#include "Platform.h"
#include "XPM.h"
#include "UniConversion.h"
#include "DBCS.h"

#include "WinTypes.h"
#include "PlatWin.h"
#if defined(USE_D2D)
#include "SurfaceD2D.h"
#include "TextRendering.h"
#include "DirectWriteParagraph.h"
#include "DirectWriteRenderer.h"
#include "DirectWriteTextLayoutCache.h"
#include "DirectWriteAsyncTextCache.h"
#include "DirectWriteLineLayout.h"
#include "Utf8PositionIndex.h"
#endif

#include "Wrapper.h"

// __uuidof is a Microsoft extension but makes COM code neater, so disable warning
#if defined(__clang__)
#pragma clang diagnostic ignored "-Wlanguage-extension-token"
#endif

using namespace Scintilla;
using namespace Scintilla::Internal;

namespace {

#if defined(USE_D2D)

D2D1_DRAW_TEXT_OPTIONS d2dDrawTextOptions = D2D1_DRAW_TEXT_OPTIONS_NONE;

HMODULE hDLLD2D{};
HMODULE hDLLD3D{};
HMODULE hDLLDWrite{};

PFN_D3D11_CREATE_DEVICE fnDCD{};

void LoadD2DOnce() noexcept {
	DWORD loadLibraryFlags = 0;
	HMODULE kernel32 = ::GetModuleHandleW(L"kernel32.dll");
	if (kernel32) {
		if (::GetProcAddress(kernel32, "SetDefaultDllDirectories")) {
			// Availability of SetDefaultDllDirectories implies Windows 8+ or
			// that KB2533623 has been installed so LoadLibraryEx can be called
			// with LOAD_LIBRARY_SEARCH_SYSTEM32.
			loadLibraryFlags = LOAD_LIBRARY_SEARCH_SYSTEM32;
		}
	}

	using D2D1CFSig = HRESULT(WINAPI *)(D2D1_FACTORY_TYPE factoryType, REFIID riid,
		CONST D2D1_FACTORY_OPTIONS *pFactoryOptions, IUnknown **factory);
	using DWriteCFSig = HRESULT(WINAPI *)(DWRITE_FACTORY_TYPE factoryType, REFIID iid,
		IUnknown **factory);

	hDLLD2D = ::LoadLibraryEx(TEXT("D2D1.DLL"), {}, loadLibraryFlags);
	D2D1CFSig fnD2DCF = DLLFunction<D2D1CFSig>(hDLLD2D, "D2D1CreateFactory");
	if (fnD2DCF) {
		const D2D1_FACTORY_OPTIONS options{};
		// A multi threaded factory in case Scintilla is used with multiple GUI threads
		fnD2DCF(D2D1_FACTORY_TYPE_MULTI_THREADED,
			__uuidof(ID2D1Factory1),
			&options,
			reinterpret_cast<IUnknown **>(&pD2DFactory));
	}
	hDLLDWrite = ::LoadLibraryEx(TEXT("DWRITE.DLL"), {}, loadLibraryFlags);
	DWriteCFSig fnDWCF = DLLFunction<DWriteCFSig>(hDLLDWrite, "DWriteCreateFactory");
	if (fnDWCF) {
		const GUID IID_IDWriteFactory2 = // 0439fc60-ca44-4994-8dee-3a9af7b732ec
		{ 0x0439fc60, 0xca44, 0x4994, { 0x8d, 0xee, 0x3a, 0x9a, 0xf7, 0xb7, 0x32, 0xec } };

		const HRESULT hr = fnDWCF(DWRITE_FACTORY_TYPE_SHARED,
			IID_IDWriteFactory2,
			reinterpret_cast<IUnknown **>(&pIDWriteFactory));
		if (SUCCEEDED(hr)) {
			// D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT
			d2dDrawTextOptions = static_cast<D2D1_DRAW_TEXT_OPTIONS>(0x00000004);
		} else {
			fnDWCF(DWRITE_FACTORY_TYPE_SHARED,
				__uuidof(IDWriteFactory1),
				reinterpret_cast<IUnknown **>(&pIDWriteFactory));
		}
	}

	hDLLD3D = ::LoadLibraryEx(TEXT("D3D11.DLL"), {}, loadLibraryFlags);
	if (!hDLLD3D) {
		Platform::DebugPrintf("Direct3D not loaded\n");
	}
	fnDCD = DLLFunction<PFN_D3D11_CREATE_DEVICE>(hDLLD3D, "D3D11CreateDevice");
	if (!fnDCD) {
		Platform::DebugPrintf("Direct3D does not have D3D11CreateDevice\n");
	}
}

struct FontDirectWrite : public Font {
	winrt::com_ptr<IDWriteTextFormat> pTextFormat;
	mutable std::unique_ptr<DirectWriteTextLayoutCache> drawingLayouts;
	mutable std::unique_ptr<DirectWriteAsyncTextCache> drawingPixels;
	mutable std::unique_ptr<PaintGlyphCache> paintGlyphs;
	mutable std::unique_ptr<DirectWriteTextWidthCache> textWidths;
	FontQuality extraFontFlag = FontQuality::QualityDefault;
	CharacterSet characterSet = CharacterSet::Ansi;
	static constexpr FLOAT minimalAscent = 2.0f;
	FLOAT yAscent = minimalAscent;
	FLOAT yDescent = 1.0f;
	FLOAT yInternalLeading = 0.0f;

	explicit FontDirectWrite(const FontParameters &fp) :
		extraFontFlag(fp.extraFontFlag),
		characterSet(fp.characterSet) {
		const std::wstring wsFace = WStringFromUTF8(fp.faceName);
		const std::wstring wsLocale = WStringFromUTF8(fp.localeName);
		const FLOAT fHeight = static_cast<FLOAT>(fp.size);
		const DWRITE_FONT_STYLE style = fp.italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL;
		HRESULT hr = pIDWriteFactory->CreateTextFormat(wsFace.c_str(), nullptr,
			static_cast<DWRITE_FONT_WEIGHT>(fp.weight),
			style,
			static_cast<DWRITE_FONT_STRETCH>(fp.stretch),
				fHeight, wsLocale.c_str(), pTextFormat.put());
		if (hr == E_INVALIDARG) {
			// Possibly a bad locale name like "/" so try "en-us".
			hr = pIDWriteFactory->CreateTextFormat(wsFace.c_str(), nullptr,
				static_cast<DWRITE_FONT_WEIGHT>(fp.weight),
				style,
				static_cast<DWRITE_FONT_STRETCH>(fp.stretch),
				fHeight, L"en-us", pTextFormat.put());
		}
		if (SUCCEEDED(hr)) {
			pTextFormat->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);

			if (TextLayout pTextLayout = LayoutCreate(L"X", pTextFormat.get())) {
				constexpr int maxLines = 2;
				DWRITE_LINE_METRICS lineMetrics[maxLines]{};
				UINT32 lineCount = 0;
				hr = pTextLayout->GetLineMetrics(lineMetrics, maxLines, &lineCount);
				if (SUCCEEDED(hr)) {
					yAscent = lineMetrics[0].baseline;
					yDescent = lineMetrics[0].height - lineMetrics[0].baseline;

					FLOAT emHeight;
					hr = pTextLayout->GetFontSize(0, &emHeight);
					if (SUCCEEDED(hr)) {
						yInternalLeading = lineMetrics[0].height - emHeight;
					}
				}
				pTextFormat->SetLineSpacing(DWRITE_LINE_SPACING_METHOD_UNIFORM, lineMetrics[0].height, lineMetrics[0].baseline);
			}
		}
	}
	// Copy the immutable font state; each copy starts with empty caches.
	FontDirectWrite(const FontDirectWrite &other) noexcept {
		pTextFormat = other.pTextFormat;
		extraFontFlag = other.extraFontFlag;
		characterSet = other.characterSet;
		yAscent = other.yAscent;
		yDescent = other.yDescent;
		yInternalLeading = other.yInternalLeading;
	}
	// Deleted so FontDirectWrite objects can not be copied.
	FontDirectWrite(FontDirectWrite &&) = delete;
	FontDirectWrite &operator=(const FontDirectWrite &) = delete;
	FontDirectWrite &operator=(FontDirectWrite &&) = delete;
	~FontDirectWrite() noexcept override = default;

	// WidthText runs on the owner thread. Parallel workers use MeasureWidths,
	// whose mutable position measurements are not shared with this cache.
	FLOAT TextWidth(std::wstring_view text, DirectWritePrefixLayouts *paint = nullptr) const {
		if (!textWidths) textWidths = std::make_unique<DirectWriteTextWidthCache>(pIDWriteFactory, pTextFormat.get());
		return textWidths->Get(text, paint);
	}

	[[nodiscard]] int CodePageText(int codePage) const noexcept {
		if (!(codePage == CpUtf8) && (characterSet != CharacterSet::Ansi)) {
			codePage = CodePageFromCharSet(characterSet, codePage);
		}
		return codePage;
	}

	static const FontDirectWrite *Cast(const Font *font_) {
		const FontDirectWrite *pfm = dynamic_cast<const FontDirectWrite *>(font_);
		PLATFORM_ASSERT(pfm);
		if (!pfm) {
			throw std::runtime_error("SurfaceD2D::SetFont: wrong Font type.");
		}
		return pfm;
	}
};

constexpr D2D1_RECT_F RectangleFromPRectangle(PRectangle rc) noexcept {
	return {
		static_cast<FLOAT>(rc.left),
		static_cast<FLOAT>(rc.top),
		static_cast<FLOAT>(rc.right),
		static_cast<FLOAT>(rc.bottom)
	};
}

constexpr D2D1_POINT_2F DPointFromPoint(Point point) noexcept {
	return { static_cast<FLOAT>(point.x), static_cast<FLOAT>(point.y) };
}

constexpr Supports SupportsD2D[] = {
	Supports::LineDrawsFinal,
	Supports::FractionalStrokeWidth,
	Supports::TranslucentStroke,
	Supports::PixelModification,
	Supports::ThreadSafeMeasureWidths,
};

constexpr D2D1_RECT_F RectangleInset(D2D1_RECT_F rect, FLOAT inset) noexcept {
	return D2D1_RECT_F{
		rect.left + inset,
		rect.top + inset,
		rect.right - inset,
		rect.bottom - inset };
}

constexpr D2D_COLOR_F ColorFromColourAlpha(ColourRGBA colour) noexcept {
	return D2D_COLOR_F{
		colour.GetRedComponent(),
		colour.GetGreenComponent(),
		colour.GetBlueComponent(),
		colour.GetAlphaComponent()
	};
}

class BlobInline;

class SurfaceD2D : public Surface {
	SurfaceMode mode;

	// Text measuring surface: both pRenderTarget and pBitmapRenderTarget are null.
	// Window surface: pRenderTarget is valid but not pBitmapRenderTarget.
	// Bitmap drawing surface: both pRenderTarget and pBitmapRenderTarget are valid and the same.
	winrt::com_ptr<ID2D1RenderTarget> pRenderTarget;
	winrt::com_ptr<ID2D1BitmapRenderTarget> pBitmapRenderTarget;
	int clipsActive = 0;
	bool textPrefetch = false;
	bool textPrefetchSupported = false;
	std::unique_ptr<DirectWritePrefixLayouts> prefixLayouts;
	unsigned drawingLayoutMisses = 0;

	BrushSolid pBrush = nullptr;

	static constexpr FontQuality invalidFontQuality = FontQuality::QualityMask;
	FontQuality fontQuality = invalidFontQuality;
	int logPixelsY = USER_DEFAULT_SCREEN_DPI;
	int deviceScaleFactor = 1;
	WindowID windowId; // Used to access chevron folding font

	void Clear() noexcept;
	void SetFontQuality(FontQuality extraFontFlag);
	HRESULT GetBitmap(ID2D1Bitmap **ppBitmap);
	void SetDeviceScaleFactor(const ID2D1RenderTarget *const pD2D1RenderTarget) noexcept;

public:
	void SetTextPrefetch(bool enabled) noexcept {
		textPrefetch = enabled;
		textPrefetchSupported = enabled && d2dDrawTextOptions == D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT &&
			DirectWriteAsyncTextCache::SupportsTarget(pRenderTarget.get());
	}
	bool CanPrefetchText() const noexcept override {
		return textPrefetch && textPrefetchSupported && DirectWriteAsyncTextCache::CanRequest();
	}
	SurfaceD2D() noexcept = default;
	std::shared_ptr<IBackgroundLineService> CreateBackgroundLineService() override;
	unsigned DrawingLayoutMisses() const noexcept override { return drawingLayoutMisses; }
	SurfaceD2D(ID2D1RenderTarget *pRenderTargetCompatible, int width, int height, SurfaceMode mode_, int logPixelsY_) noexcept;
	// Deleted so SurfaceD2D objects can not be copied.
	SurfaceD2D(const SurfaceD2D &) = delete;
	SurfaceD2D(SurfaceD2D &&) = delete;
	SurfaceD2D &operator=(const SurfaceD2D &) = delete;
	SurfaceD2D &operator=(SurfaceD2D &&) = delete;
	~SurfaceD2D() noexcept override;

	void SetScale(WindowID wid) noexcept;
	void Init(WindowID wid) override;
	void Init(SurfaceID sid, WindowID wid) override;
	std::unique_ptr<Surface> AllocatePixMap(int width, int height) override;

	void SetMode(SurfaceMode mode_) override;

	void Release() noexcept override;
	int SupportsFeature(Supports feature) noexcept override;
	bool Initialised() override;

	void D2DPenColourAlpha(ColourRGBA fore) noexcept;
	int LogPixelsY() override;
	int PixelDivisions() override;
	int DeviceHeightFont(int points) override;
	void LineDraw(Point start, Point end, Stroke stroke) override;
	static Geometry GeometricFigure(const Point *pts, size_t npts, D2D1_FIGURE_BEGIN figureBegin) noexcept;
	void PolyLine(const Point *pts, size_t npts, Stroke stroke) override;
	void Polygon(const Point *pts, size_t npts, FillStroke fillStroke) override;
	void RectangleDraw(PRectangle rc, FillStroke fillStroke) override;
	void RectangleFrame(PRectangle rc, Stroke stroke) override;
	void ClearRectangle(PRectangle rc); // Mica: Empty the area in the rectangle
	void FillRectangle(PRectangle rc, Fill fill) override;
	void FillRectangleAligned(PRectangle rc, Fill fill) override;
	void FillRectangle(PRectangle rc, Surface &surfacePattern) override;
	void RoundedRectangle(PRectangle rc, FillStroke fillStroke) override;
	void AlphaRectangle(PRectangle rc, XYPOSITION cornerSize, FillStroke fillStroke) override;
	void GradientRectangle(PRectangle rc, const std::vector<ColourStop> &stops, GradientOptions options) override;
	void DrawRGBAImage(PRectangle rc, int width, int height, const unsigned char *pixelsImage) override;
	void Ellipse(PRectangle rc, FillStroke fillStroke) override;
	void Stadium(PRectangle rc, FillStroke fillStroke, Ends ends) override;
	void Copy(PRectangle rc, Point from, Surface &surfaceSource) override;

	std::unique_ptr<IScreenLineLayout> Layout(const IScreenLine *screenLine) override;
	const void *LayoutCacheIdentity() const noexcept override { return pIDWriteFactory; }
	bool NeedsParagraphLayout(std::string_view text) const override;
	std::shared_ptr<IParagraphLayout> LayoutParagraph(const IScreenLine *line, bool rightToLeft, Wrap wrap,
		XYPOSITION leadingPadding, XYPOSITION trailingPadding, std::shared_ptr<const ParagraphRunCache> *reuse, bool uniformText) override;
	void DrawParagraph(IParagraphLayout &paragraph, size_t line, const Font *font, Point origin, PRectangle clip,
		const std::vector<ParagraphColourRun> &colours) override;

	void DrawTextCommon(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text, int codePageOverride, UINT fuOptions);

	void DrawTextNoClip(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text, ColourRGBA fore, ColourRGBA back) override;
	void DrawTextClipped(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text, ColourRGBA fore, ColourRGBA back) override;
	void DrawTextTransparent(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text, ColourRGBA fore) override;
	void MeasureWidths(const Font *font_, std::string_view text, XYPOSITION *positions) override;
	XYPOSITION WidthText(const Font *font_, std::string_view text) override;

	void DrawTextNoClipUTF8(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text, ColourRGBA fore, ColourRGBA back) override;
	void DrawTextClippedUTF8(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text, ColourRGBA fore, ColourRGBA back) override;
	void DrawTextTransparentUTF8(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text, ColourRGBA fore) override;
	void MeasureWidthsUTF8(const Font *font_, std::string_view text, XYPOSITION *positions) override;
	DirectWritePrefixLayouts *PaintPrefixes() noexcept;
	void MeasurePrefixWidthsUTF8(const Font *font_, std::string_view text, XYPOSITION *positions) override;
	XYPOSITION WidthTextUTF8(const Font *font_, std::string_view text) override;

	XYPOSITION Ascent(const Font *font_) override;
	XYPOSITION Descent(const Font *font_) override;
	XYPOSITION InternalLeading(const Font *font_) override;
	XYPOSITION Height(const Font *font_) override;
	XYPOSITION AverageCharWidth(const Font *font_) override;

	void SetClip(PRectangle rc) override;
	void PopClip() override;
	void FlushCachedState() override;
	void FlushDrawing() override;

	WindowID GetWindowId() const;
};

SurfaceD2D::SurfaceD2D(ID2D1RenderTarget *pRenderTargetCompatible, int width, int height, SurfaceMode mode_, int logPixelsY_) noexcept {
	const D2D1_SIZE_F desiredSize = D2D1::SizeF(static_cast<float>(width), static_cast<float>(height));
	D2D1_PIXEL_FORMAT desiredFormat;
#ifdef __MINGW32__
	desiredFormat.format = DXGI_FORMAT_UNKNOWN;
#else
	desiredFormat = pRenderTargetCompatible->GetPixelFormat();
#endif
	desiredFormat.alphaMode = D2D1_ALPHA_MODE_PREMULTIPLIED; // Mica: Was D2D1_ALPHA_MODE_IGNORE
	const HRESULT hr = pRenderTargetCompatible->CreateCompatibleRenderTarget(
		&desiredSize, nullptr, &desiredFormat, D2D1_COMPATIBLE_RENDER_TARGET_OPTIONS_NONE, pBitmapRenderTarget.put());
	if (SUCCEEDED(hr)) {
		pRenderTarget = pBitmapRenderTarget;
		SetDeviceScaleFactor(pRenderTarget.get());
		pRenderTarget->BeginDraw();
	}
	mode = mode_;
	logPixelsY = logPixelsY_;
}

SurfaceD2D::~SurfaceD2D() noexcept {
	Clear();
}

void SurfaceD2D::Clear() noexcept {
	prefixLayouts.reset();
	pBrush = nullptr;
	if (pRenderTarget) {
		while (clipsActive) {
			pRenderTarget->PopAxisAlignedClip();
			clipsActive--;
		}
		if (pBitmapRenderTarget) {
			pRenderTarget->EndDraw();
		}
	}
	pRenderTarget = nullptr;
	pBitmapRenderTarget = nullptr;
}

void SurfaceD2D::Release() noexcept {
	Clear();
}

void SurfaceD2D::SetScale(WindowID wid) noexcept {
	windowId = wid; // For chevron icon
	fontQuality = invalidFontQuality;
	logPixelsY = DpiForWindow(wid);
}

int SurfaceD2D::SupportsFeature(Supports feature) noexcept {
	for (const Supports f : SupportsD2D) {
		if (f == feature)
			return 1;
	}
	return 0;
}

bool SurfaceD2D::Initialised() {
	return pRenderTarget != nullptr;
}

void SurfaceD2D::Init(WindowID wid) {
	Release();
	SetScale(wid);
}

void SurfaceD2D::Init(SurfaceID sid, WindowID wid) {
	Release();
	SetScale(wid);
	pRenderTarget.copy_from(static_cast<ID2D1RenderTarget *>(sid));
	SetDeviceScaleFactor(pRenderTarget.get());
}

std::unique_ptr<Surface> SurfaceD2D::AllocatePixMap(int width, int height) {
	std::unique_ptr<SurfaceD2D> surf = std::make_unique<SurfaceD2D>(pRenderTarget.get(), width, height, mode, logPixelsY);
	return surf;
}

void SurfaceD2D::SetMode(SurfaceMode mode_) {
	mode = mode_;
}

HRESULT SurfaceD2D::GetBitmap(ID2D1Bitmap **ppBitmap) {
	PLATFORM_ASSERT(pBitmapRenderTarget);
	return pBitmapRenderTarget->GetBitmap(ppBitmap);
}

void SurfaceD2D::D2DPenColourAlpha(ColourRGBA fore) noexcept {
	if (pRenderTarget) {
		const D2D_COLOR_F col = ColorFromColourAlpha(fore);
		if (pBrush) {
			pBrush->SetColor(col);
		} else {
			const HRESULT hr = pRenderTarget->CreateSolidColorBrush(col, pBrush.put());
			if (!SUCCEEDED(hr)) {
				pBrush = nullptr;
			}
		}
	}
}

void SurfaceD2D::SetFontQuality(FontQuality extraFontFlag) {
	if (pRenderTarget && fontQuality != extraFontFlag) {
		// Antialiasing is target state, independent of optional DirectWrite
		// rendering parameters. Measuring surfaces must not consume the update.
		pRenderTarget->SetTextAntialiasMode(TextAntialiasMode(extraFontFlag));
		fontQuality = extraFontFlag;
	}
}

int SurfaceD2D::LogPixelsY() {
	return logPixelsY;
}

void SurfaceD2D::SetDeviceScaleFactor(const ID2D1RenderTarget *const pD2D1RenderTarget) noexcept {
	FLOAT dpiX = 0.f;
	FLOAT dpiY = 0.f;
	pD2D1RenderTarget->GetDpi(&dpiX, &dpiY);
	deviceScaleFactor = static_cast<int>(dpiX / dpiDefault);
}

int SurfaceD2D::PixelDivisions() {
	return deviceScaleFactor;
}

int SurfaceD2D::DeviceHeightFont(int points) {
	return ::MulDiv(points, LogPixelsY(), pointsPerInch);
}

constexpr FLOAT mitreLimit = 4.0f;

void SurfaceD2D::LineDraw(Point start, Point end, Stroke stroke) {
	D2DPenColourAlpha(stroke.colour);

	D2D1_STROKE_STYLE_PROPERTIES strokeProps {};
	strokeProps.startCap = D2D1_CAP_STYLE_SQUARE;
	strokeProps.endCap = D2D1_CAP_STYLE_SQUARE;
	strokeProps.dashCap = D2D1_CAP_STYLE_FLAT;
	strokeProps.lineJoin = D2D1_LINE_JOIN_MITER;
	strokeProps.miterLimit = mitreLimit;
	strokeProps.dashStyle = D2D1_DASH_STYLE_SOLID;
	strokeProps.dashOffset = 0;

	// get the stroke style to apply
	if (const StrokeStyle pStrokeStyle = StrokeStyleCreate(strokeProps)) {
		pRenderTarget->DrawLine(
			DPointFromPoint(start),
			DPointFromPoint(end), pBrush.get(), stroke.WidthF(), pStrokeStyle.get());
	}
}

Geometry SurfaceD2D::GeometricFigure(const Point *pts, size_t npts, D2D1_FIGURE_BEGIN figureBegin) noexcept {
	Geometry geometry = GeometryCreate();
	if (geometry) {
		if (const GeometrySink sink = GeometrySinkCreate(geometry.get())) {
			sink->BeginFigure(DPointFromPoint(pts[0]), figureBegin);
			for (size_t i = 1; i < npts; i++) {
				sink->AddLine(DPointFromPoint(pts[i]));
			}
			sink->EndFigure((figureBegin == D2D1_FIGURE_BEGIN_FILLED) ?
				D2D1_FIGURE_END_CLOSED : D2D1_FIGURE_END_OPEN);
			sink->Close();
		}
	}
	return geometry;
}

void SurfaceD2D::PolyLine(const Point *pts, size_t npts, Stroke stroke) {
	PLATFORM_ASSERT(pRenderTarget && (npts > 1));
	if (!pRenderTarget || (npts <= 1)) {
		return;
	}

	const Geometry geometry = GeometricFigure(pts, npts, D2D1_FIGURE_BEGIN_HOLLOW);
	PLATFORM_ASSERT(geometry);
	if (!geometry) {
		return;
	}

	D2DPenColourAlpha(stroke.colour);
	D2D1_STROKE_STYLE_PROPERTIES strokeProps {};
	strokeProps.startCap = D2D1_CAP_STYLE_ROUND;
	strokeProps.endCap = D2D1_CAP_STYLE_ROUND;
	strokeProps.dashCap = D2D1_CAP_STYLE_FLAT;
	strokeProps.lineJoin = D2D1_LINE_JOIN_MITER;
	strokeProps.miterLimit = mitreLimit;
	strokeProps.dashStyle = D2D1_DASH_STYLE_SOLID;
	strokeProps.dashOffset = 0;

	// get the stroke style to apply
	if (const StrokeStyle pStrokeStyle = StrokeStyleCreate(strokeProps)) {
		pRenderTarget->DrawGeometry(geometry.get(), pBrush.get(), stroke.WidthF(), pStrokeStyle.get());
	}
}

void SurfaceD2D::Polygon(const Point *pts, size_t npts, FillStroke fillStroke) {
	PLATFORM_ASSERT(pRenderTarget && (npts > 2));
	if (pRenderTarget) {
		const Geometry geometry = GeometricFigure(pts, npts, D2D1_FIGURE_BEGIN_FILLED);
		PLATFORM_ASSERT(geometry);
		if (geometry) {
			D2DPenColourAlpha(fillStroke.fill.colour);
			pRenderTarget->FillGeometry(geometry.get(), pBrush.get());
			D2DPenColourAlpha(fillStroke.stroke.colour);
			pRenderTarget->DrawGeometry(geometry.get(), pBrush.get(), fillStroke.stroke.WidthF());
		}
	}
}

void SurfaceD2D::RectangleDraw(PRectangle rc, FillStroke fillStroke) {
	if (!pRenderTarget)
		return;
	const D2D1_RECT_F rect = RectangleFromPRectangle(rc);
	const D2D1_RECT_F rectFill = RectangleInset(rect, fillStroke.stroke.WidthF());
	const float halfStroke = fillStroke.stroke.WidthF() / 2.0f;
	const D2D1_RECT_F rectOutline = RectangleInset(rect, halfStroke);

	D2DPenColourAlpha(fillStroke.fill.colour);
	pRenderTarget->FillRectangle(&rectFill, pBrush.get());
	D2DPenColourAlpha(fillStroke.stroke.colour);
	pRenderTarget->DrawRectangle(&rectOutline, pBrush.get(), fillStroke.stroke.WidthF());
}

void SurfaceD2D::RectangleFrame(PRectangle rc, Stroke stroke) {
	if (pRenderTarget) {
		const XYPOSITION halfStroke = stroke.width / 2.0f;
		const D2D1_RECT_F rectangle1 = RectangleFromPRectangle(rc.Inset(halfStroke));
		D2DPenColourAlpha(stroke.colour);
		pRenderTarget->DrawRectangle(&rectangle1, pBrush.get(), stroke.WidthF());
	}
}

void SurfaceD2D::ClearRectangle(PRectangle rc) // Mica: We still need to empty the space
{
	if (pRenderTarget)
	{
		SetClip(rc);
		pRenderTarget->Clear();
		PopClip();
	}
}

void SurfaceD2D::FillRectangle(PRectangle rc, Fill fill) {
	if (pRenderTarget) {
		if (fill.colour.GetAlpha() == 0)
		{
			ClearRectangle(rc);
		}
		else
		{
			D2DPenColourAlpha(fill.colour);
			const D2D1_RECT_F rectangle = RectangleFromPRectangle(rc);
			pRenderTarget->FillRectangle(&rectangle, pBrush.get());
		}
	}
}

void SurfaceD2D::FillRectangleAligned(PRectangle rc, Fill fill) {
	FillRectangle(PixelAlign(rc, PixelDivisions()), fill);
}

void SurfaceD2D::FillRectangle(PRectangle rc, Surface &surfacePattern) {
	SurfaceD2D *psurfOther = dynamic_cast<SurfaceD2D *>(&surfacePattern);
	PLATFORM_ASSERT(psurfOther);
	if (!psurfOther) {
		throw std::runtime_error("SurfaceD2D::FillRectangle: wrong Surface type.");
	}
	winrt::com_ptr<ID2D1Bitmap> pBitmap;
	HRESULT hr = psurfOther->GetBitmap(pBitmap.put());
	if (SUCCEEDED(hr) && pBitmap) {
		winrt::com_ptr<ID2D1BitmapBrush> pBitmapBrush;
		const D2D1_BITMAP_BRUSH_PROPERTIES brushProperties =
	        D2D1::BitmapBrushProperties(D2D1_EXTEND_MODE_WRAP, D2D1_EXTEND_MODE_WRAP,
			D2D1_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR);
		// Create the bitmap brush.
		hr = pRenderTarget->CreateBitmapBrush(pBitmap.get(), brushProperties, pBitmapBrush.put());
		if (SUCCEEDED(hr) && pBitmapBrush) {
			ClearRectangle(rc); // Mica: Transparent folding margin
			pRenderTarget->FillRectangle(
				RectangleFromPRectangle(rc),
				pBitmapBrush.get());
		}
	}
}

void SurfaceD2D::RoundedRectangle(PRectangle rc, FillStroke fillStroke) {
	if (pRenderTarget) {
		const FLOAT minDimension = static_cast<FLOAT>(std::min(rc.Width(), rc.Height())) / 2.0f;
		const FLOAT radius = std::min(4.0f, minDimension);
		if (fillStroke.fill.colour == fillStroke.stroke.colour) {
			const D2D1_ROUNDED_RECT roundedRectFill = {
				RectangleFromPRectangle(rc),
				radius, radius };
			D2DPenColourAlpha(fillStroke.fill.colour);
			pRenderTarget->FillRoundedRectangle(roundedRectFill, pBrush.get());
		} else {
			const D2D1_ROUNDED_RECT roundedRectFill = {
				RectangleFromPRectangle(rc.Inset(1.0)),
				radius-1, radius-1 };
			D2DPenColourAlpha(fillStroke.fill.colour);
			pRenderTarget->FillRoundedRectangle(roundedRectFill, pBrush.get());

			const D2D1_ROUNDED_RECT roundedRect = {
				RectangleFromPRectangle(rc.Inset(0.5)),
				radius, radius };
			D2DPenColourAlpha(fillStroke.stroke.colour);
			pRenderTarget->DrawRoundedRectangle(roundedRect, pBrush.get(), fillStroke.stroke.WidthF());
		}
	}
}

void SurfaceD2D::AlphaRectangle(PRectangle rc, XYPOSITION cornerSize, FillStroke fillStroke) {
	const D2D1_RECT_F rect = RectangleFromPRectangle(rc);
	const D2D1_RECT_F rectFill = RectangleInset(rect, fillStroke.stroke.WidthF());
	const float halfStroke = fillStroke.stroke.WidthF() / 2.0f;
	const D2D1_RECT_F rectOutline = RectangleInset(rect, halfStroke);
	if (pRenderTarget) {
		if (cornerSize == 0) {
			// When corner size is zero, draw square rectangle to prevent blurry pixels at corners
			D2DPenColourAlpha(fillStroke.fill.colour);
			pRenderTarget->FillRectangle(rectFill, pBrush.get());

			D2DPenColourAlpha(fillStroke.stroke.colour);
			pRenderTarget->DrawRectangle(rectOutline, pBrush.get(), fillStroke.stroke.WidthF());
		} else {
			const float cornerSizeF = static_cast<float>(cornerSize);
			const D2D1_ROUNDED_RECT roundedRectFill = {
				rectFill, cornerSizeF - 1.0f, cornerSizeF - 1.0f };
			D2DPenColourAlpha(fillStroke.fill.colour);
			pRenderTarget->FillRoundedRectangle(roundedRectFill, pBrush.get());

			const D2D1_ROUNDED_RECT roundedRect = {
				rectOutline, cornerSizeF, cornerSizeF};
			D2DPenColourAlpha(fillStroke.stroke.colour);
			pRenderTarget->DrawRoundedRectangle(roundedRect, pBrush.get(), fillStroke.stroke.WidthF());
		}
	}
}

void SurfaceD2D::GradientRectangle(PRectangle rc, const std::vector<ColourStop> &stops, GradientOptions options) {
	if (pRenderTarget) {
		D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES lgbp {
			DPointFromPoint(Point(rc.left, rc.top)), {}
		};
		switch (options) {
		case GradientOptions::leftToRight:
			lgbp.endPoint = DPointFromPoint(Point(rc.right, rc.top));
			break;
		case GradientOptions::topToBottom:
		default:
			lgbp.endPoint = DPointFromPoint(Point(rc.left, rc.bottom));
			break;
		}

		std::vector<D2D1_GRADIENT_STOP> gradientStops;
		for (const ColourStop &stop : stops) {
			gradientStops.push_back({ static_cast<FLOAT>(stop.position), ColorFromColourAlpha(stop.colour) });
		}
		winrt::com_ptr<ID2D1GradientStopCollection> pGradientStops;
		HRESULT hr = pRenderTarget->CreateGradientStopCollection(
			gradientStops.data(), static_cast<UINT32>(gradientStops.size()), pGradientStops.put());
		if (FAILED(hr) || !pGradientStops) {
			return;
		}
		winrt::com_ptr<ID2D1LinearGradientBrush> pBrushLinear;
		hr = pRenderTarget->CreateLinearGradientBrush(
			lgbp, pGradientStops.get(), pBrushLinear.put());
		if (SUCCEEDED(hr) && pBrushLinear) {
			const D2D1_RECT_F rectangle = RectangleFromPRectangle(PRectangle(
				std::round(rc.left), rc.top, std::round(rc.right), rc.bottom));
			pRenderTarget->FillRectangle(&rectangle, pBrushLinear.get());
		}
	}
}

void SurfaceD2D::DrawRGBAImage(PRectangle rc, int width, int height, const unsigned char *pixelsImage) {
	if (pRenderTarget) {
		if (rc.Width() > width)
			rc.left += std::floor((rc.Width() - width) / 2);
		rc.right = rc.left + width;
		if (rc.Height() > height)
			rc.top += std::floor((rc.Height() - height) / 2);
		rc.bottom = rc.top + height;

		std::vector<unsigned char> image(RGBAImage::bytesPerPixel * height * width);
		RGBAImage::BGRAFromRGBA(image.data(), pixelsImage, static_cast<ptrdiff_t>(height) * width);

		winrt::com_ptr<ID2D1Bitmap> bitmap;
		const D2D1_SIZE_U size = D2D1::SizeU(width, height);
		const D2D1_BITMAP_PROPERTIES props = {{DXGI_FORMAT_B8G8R8A8_UNORM,
		    D2D1_ALPHA_MODE_PREMULTIPLIED}, 72.0, 72.0};
		const HRESULT hr = pRenderTarget->CreateBitmap(size, image.data(),
                  width * 4, &props, bitmap.put());
		if (SUCCEEDED(hr)) {
			const D2D1_RECT_F rcDestination = RectangleFromPRectangle(rc);
			pRenderTarget->DrawBitmap(bitmap.get(), rcDestination);
		}
	}
}

void SurfaceD2D::Ellipse(PRectangle rc, FillStroke fillStroke) {
	if (!pRenderTarget)
		return;
	const D2D1_POINT_2F centre = DPointFromPoint(rc.Centre());

	const FLOAT radiusFill = static_cast<FLOAT>((rc.Width() / 2.0f) - fillStroke.stroke.width);
	const D2D1_ELLIPSE ellipseFill = { centre, radiusFill, radiusFill };

	D2DPenColourAlpha(fillStroke.fill.colour);
	pRenderTarget->FillEllipse(ellipseFill, pBrush.get());

	const FLOAT radiusOutline = static_cast<FLOAT>((rc.Width() / 2.0f) - (fillStroke.stroke.width / 2.0f));
	const D2D1_ELLIPSE ellipseOutline = { centre, radiusOutline, radiusOutline };

	D2DPenColourAlpha(fillStroke.stroke.colour);
	pRenderTarget->DrawEllipse(ellipseOutline, pBrush.get(), fillStroke.stroke.WidthF());
}

void SurfaceD2D::Stadium(PRectangle rc, FillStroke fillStroke, Ends ends) {
	if (!pRenderTarget)
		return;
	if (rc.Width() < rc.Height()) {
		// Can't draw nice ends so just draw a rectangle
		RectangleDraw(rc, fillStroke);
		return;
	}
	const FLOAT radius = static_cast<FLOAT>(rc.Height() / 2.0);
	const FLOAT radiusFill = radius - fillStroke.stroke.WidthF();
	const FLOAT halfStroke = fillStroke.stroke.WidthF() / 2.0f;
	if (ends == Surface::Ends::semiCircles) {
		const D2D1_RECT_F rect = RectangleFromPRectangle(rc);
		const D2D1_ROUNDED_RECT roundedRectFill = { RectangleInset(rect, fillStroke.stroke.WidthF()),
			radiusFill, radiusFill };
		D2DPenColourAlpha(fillStroke.fill.colour);
		pRenderTarget->FillRoundedRectangle(roundedRectFill, pBrush.get());

		const D2D1_ROUNDED_RECT roundedRect = { RectangleInset(rect, halfStroke),
			radius, radius };
		D2DPenColourAlpha(fillStroke.stroke.colour);
		pRenderTarget->DrawRoundedRectangle(roundedRect, pBrush.get(), fillStroke.stroke.WidthF());
	} else {
		const Ends leftSide = static_cast<Ends>(static_cast<int>(ends) & 0xf);
		const Ends rightSide = static_cast<Ends>(static_cast<int>(ends) & 0xf0);
		PRectangle rcInner = rc;
		rcInner.left += radius;
		rcInner.right -= radius;
		const Geometry pathGeometry = GeometryCreate();
		if (!pathGeometry)
			return;
		if (const GeometrySink pSink = GeometrySinkCreate(pathGeometry.get())) {
			switch (leftSide) {
				case Ends::leftFlat:
					pSink->BeginFigure(DPointFromPoint(Point(rc.left + halfStroke, rc.top + halfStroke)), D2D1_FIGURE_BEGIN_FILLED);
					pSink->AddLine(DPointFromPoint(Point(rc.left + halfStroke, rc.bottom - halfStroke)));
					break;
				case Ends::leftAngle:
					pSink->BeginFigure(DPointFromPoint(Point(rcInner.left + halfStroke, rc.top + halfStroke)), D2D1_FIGURE_BEGIN_FILLED);
					pSink->AddLine(DPointFromPoint(Point(rc.left + halfStroke, rc.Centre().y)));
					pSink->AddLine(DPointFromPoint(Point(rcInner.left + halfStroke, rc.bottom - halfStroke)));
					break;
				case Ends::semiCircles:
				default: {
						pSink->BeginFigure(DPointFromPoint(Point(rcInner.left + halfStroke, rc.top + halfStroke)), D2D1_FIGURE_BEGIN_FILLED);
						D2D1_ARC_SEGMENT segment{};
						segment.point = DPointFromPoint(Point(rcInner.left + halfStroke, rc.bottom - halfStroke));
						segment.size = D2D1::SizeF(radiusFill, radiusFill);
						segment.rotationAngle = 0.0f;
						segment.sweepDirection = D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE;
						segment.arcSize = D2D1_ARC_SIZE_SMALL;
						pSink->AddArc(segment);
					}
					break;
			}

			switch (rightSide) {
			case Ends::rightFlat:
				pSink->AddLine(DPointFromPoint(Point(rc.right - halfStroke, rc.bottom - halfStroke)));
				pSink->AddLine(DPointFromPoint(Point(rc.right - halfStroke, rc.top + halfStroke)));
				break;
			case Ends::rightAngle:
				pSink->AddLine(DPointFromPoint(Point(rcInner.right - halfStroke, rc.bottom - halfStroke)));
				pSink->AddLine(DPointFromPoint(Point(rc.right - halfStroke, rc.Centre().y)));
				pSink->AddLine(DPointFromPoint(Point(rcInner.right - halfStroke, rc.top + halfStroke)));
				break;
			case Ends::semiCircles:
			default: {
					pSink->AddLine(DPointFromPoint(Point(rcInner.right - halfStroke, rc.bottom - halfStroke)));
					D2D1_ARC_SEGMENT segment{};
					segment.point = DPointFromPoint(Point(rcInner.right - halfStroke, rc.top + halfStroke));
					segment.size = D2D1::SizeF(radiusFill, radiusFill);
					segment.rotationAngle = 0.0f;
					segment.sweepDirection = D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE;
					segment.arcSize = D2D1_ARC_SIZE_SMALL;
					pSink->AddArc(segment);
				}
				break;
			}

			pSink->EndFigure(D2D1_FIGURE_END_CLOSED);

			pSink->Close();
		}
		D2DPenColourAlpha(fillStroke.fill.colour);
		pRenderTarget->FillGeometry(pathGeometry.get(), pBrush.get());
		D2DPenColourAlpha(fillStroke.stroke.colour);
		pRenderTarget->DrawGeometry(pathGeometry.get(), pBrush.get(), fillStroke.stroke.WidthF());
	}
}

void SurfaceD2D::Copy(PRectangle rc, Point from, Surface &surfaceSource) {
	SurfaceD2D &surfOther = dynamic_cast<SurfaceD2D &>(surfaceSource);
	winrt::com_ptr<ID2D1Bitmap> pBitmap;
	const HRESULT hr = surfOther.GetBitmap(pBitmap.put());
	if (SUCCEEDED(hr) && pBitmap) {
		ClearRectangle(rc); // Mica: We need to clear since we only want the background beneath the control
		const D2D1_RECT_F rcDestination = RectangleFromPRectangle(rc);
		const D2D1_RECT_F rcSource = RectangleFromPRectangle(PRectangle(
			from.x, from.y, from.x + rc.Width(), from.y + rc.Height()));
		pRenderTarget->DrawBitmap(pBitmap.get(), rcDestination, 1.0f,
			D2D1_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR, rcSource);
	}
}

class BlobInline final : public IDWriteInlineObject {
	XYPOSITION width;

	// IUnknown
	STDMETHODIMP QueryInterface(REFIID riid, PVOID *ppv) override;
	STDMETHODIMP_(ULONG)AddRef() override;
	STDMETHODIMP_(ULONG)Release() override;

	// IDWriteInlineObject
	COM_DECLSPEC_NOTHROW STDMETHODIMP Draw(
		void *clientDrawingContext,
		IDWriteTextRenderer *renderer,
		FLOAT originX,
		FLOAT originY,
		BOOL isSideways,
		BOOL isRightToLeft,
		IUnknown *clientDrawingEffect
		) override;
	COM_DECLSPEC_NOTHROW STDMETHODIMP GetMetrics(DWRITE_INLINE_OBJECT_METRICS *metrics) override;
	COM_DECLSPEC_NOTHROW STDMETHODIMP GetOverhangMetrics(DWRITE_OVERHANG_METRICS *overhangs) override;
	COM_DECLSPEC_NOTHROW STDMETHODIMP GetBreakConditions(
		DWRITE_BREAK_CONDITION *breakConditionBefore,
		DWRITE_BREAK_CONDITION *breakConditionAfter) override;
public:
	explicit BlobInline(XYPOSITION width_=0.0f) noexcept : width(width_) {
	}
};

/// Implement IUnknown
STDMETHODIMP BlobInline::QueryInterface(REFIID riid, PVOID *ppv) {
	if (!ppv)
		return E_POINTER;
	// Never called so not checked.
	*ppv = nullptr;
	if (riid == IID_IUnknown)
		*ppv = this;
	if (riid == __uuidof(IDWriteInlineObject))
		*ppv = this;
	if (!*ppv)
		return E_NOINTERFACE;
	return S_OK;
}

STDMETHODIMP_(ULONG) BlobInline::AddRef() {
	// Lifetime tied to Platform methods so ignore any reference operations.
	return 1;
}

STDMETHODIMP_(ULONG) BlobInline::Release() {
	// Lifetime tied to Platform methods so ignore any reference operations.
	return 1;
}

/// Implement IDWriteInlineObject
COM_DECLSPEC_NOTHROW HRESULT STDMETHODCALLTYPE BlobInline::Draw(
	void*,
	IDWriteTextRenderer*,
	FLOAT,
	FLOAT,
	BOOL,
	BOOL,
	IUnknown*) {
	// Since not performing drawing, not necessary to implement
	// Could be implemented by calling back into platform-independent code.
	// This would allow more of the drawing to be mediated through DirectWrite.
	return S_OK;
}

COM_DECLSPEC_NOTHROW HRESULT STDMETHODCALLTYPE BlobInline::GetMetrics(
	DWRITE_INLINE_OBJECT_METRICS *metrics
) {
	if (!metrics)
		return E_POINTER;
	metrics->width = static_cast<FLOAT>(width);
	metrics->height = 2;
	metrics->baseline = 1;
	metrics->supportsSideways = FALSE;
	return S_OK;
}

COM_DECLSPEC_NOTHROW HRESULT STDMETHODCALLTYPE BlobInline::GetOverhangMetrics(
	DWRITE_OVERHANG_METRICS *overhangs
) {
	if (!overhangs)
		return E_POINTER;
	overhangs->left = 0;
	overhangs->top = 0;
	overhangs->right = 0;
	overhangs->bottom = 0;
	return S_OK;
}

COM_DECLSPEC_NOTHROW HRESULT STDMETHODCALLTYPE BlobInline::GetBreakConditions(
	DWRITE_BREAK_CONDITION *breakConditionBefore,
	DWRITE_BREAK_CONDITION *breakConditionAfter
) {
	if (!breakConditionBefore || !breakConditionAfter)
		return E_POINTER;
	// Since not performing 2D layout, not necessary to implement
	*breakConditionBefore = DWRITE_BREAK_CONDITION_NEUTRAL;
	*breakConditionAfter = DWRITE_BREAK_CONDITION_NEUTRAL;
	return S_OK;
}

class ScreenLineLayout : public IScreenLineLayout {
	std::string text;
	std::wstring buffer;
	Utf8PositionIndex positions;
	std::vector<BlobInline> blobs;
	// textLayout depends on blobs so must be declared after blobs so it is destroyed before blobs.
	TextLayout textLayout;
	bool cacheable = false;
	static bool FillTextLayoutFormats(const IScreenLine *screenLine, IDWriteTextLayout *textLayout, std::vector<BlobInline> &blobs);
	static std::wstring ReplaceRepresentation(std::string_view text);
	UINT32 GetPositionInLayout(size_t position) const;
public:
	explicit ScreenLineLayout(const IScreenLine *screenLine);
	// Deleted so ScreenLineLayout objects can not be copied
	ScreenLineLayout(const ScreenLineLayout &) = delete;
	ScreenLineLayout(ScreenLineLayout &&) = delete;
	ScreenLineLayout &operator=(const ScreenLineLayout &) = delete;
	ScreenLineLayout &operator=(ScreenLineLayout &&) = delete;
	~ScreenLineLayout() noexcept override = default;
	bool IsCacheable() const noexcept override { return cacheable; }
	size_t PositionFromX(XYPOSITION xDistance, bool charPosition) override;
	XYPOSITION XFromPosition(size_t caretPosition) override;
	std::vector<Interval> FindRangeIntervals(size_t start, size_t end) override;
};

// Each char can have its own style, so we fill the textLayout with the textFormat of each char

bool ScreenLineLayout::FillTextLayoutFormats(const IScreenLine *screenLine, IDWriteTextLayout *textLayout, std::vector<BlobInline> &blobs) {
	// Reserve enough entries up front so they are not moved and the pointers handed
	// to textLayout remain valid.
	const ptrdiff_t numRepresentations = screenLine->RepresentationCount();
	std::string_view text = screenLine->Text();
	const ptrdiff_t numTabs = std::count(std::begin(text), std::end(text), '\t');
	blobs.reserve(numRepresentations + numTabs);
	bool complete = true;

	// Apply font properties once per contiguous font run. Resolve all fonts
	// before measuring tabs, so their positions use the actual preceding text.
	UINT32 layoutPosition = 0;
	for (size_t bytePosition = 0; bytePosition < text.size();) {
		const FontDirectWrite *pfm =
			dynamic_cast<const FontDirectWrite *>(screenLine->FontOfPosition(bytePosition));
		if (!pfm) {
			throw std::runtime_error("FillTextLayoutFormats: wrong Font type.");
		}
		if (!pfm->pTextFormat) return false;

		// TextWide uses the conversion units, including noncharacters and a
		// truncated final unit. Drawing-byte classification splits these units.
		size_t runEnd = bytePosition + UTF8BytesOfLead[static_cast<unsigned char>(text[bytePosition])];
		while (runEnd < text.size() && screenLine->FontOfPosition(runEnd) == pfm)
			runEnd += UTF8BytesOfLead[static_cast<unsigned char>(text[runEnd])];
		const auto units = static_cast<UINT32>(UTF16Length(text.substr(bytePosition, runEnd - bytePosition)));
		const DWRITE_TEXT_RANGE fontRange{ layoutPosition, units };

		const unsigned int fontFamilyNameSize = pfm->pTextFormat->GetFontFamilyNameLength();
		std::wstring fontFamilyName(fontFamilyNameSize, 0);
		const HRESULT hrFamily = pfm->pTextFormat->GetFontFamilyName(fontFamilyName.data(), fontFamilyNameSize + 1);
		complete &= SUCCEEDED(hrFamily);
		if (SUCCEEDED(hrFamily)) {
			complete &= SUCCEEDED(textLayout->SetFontFamilyName(fontFamilyName.c_str(), fontRange));
		}

		complete &= SUCCEEDED(textLayout->SetFontSize(pfm->pTextFormat->GetFontSize(), fontRange));
		complete &= SUCCEEDED(textLayout->SetFontWeight(pfm->pTextFormat->GetFontWeight(), fontRange));
		complete &= SUCCEEDED(textLayout->SetFontStyle(pfm->pTextFormat->GetFontStyle(), fontRange));

		const unsigned int localeNameSize = pfm->pTextFormat->GetLocaleNameLength();
		std::wstring localeName(localeNameSize, 0);
		const HRESULT hrLocale = pfm->pTextFormat->GetLocaleName(localeName.data(), localeNameSize + 1);
		complete &= SUCCEEDED(hrLocale);
		if (SUCCEEDED(hrLocale)) {
			complete &= SUCCEEDED(textLayout->SetLocaleName(localeName.c_str(), fontRange));
		}

		complete &= SUCCEEDED(textLayout->SetFontStretch(pfm->pTextFormat->GetFontStretch(), fontRange));

		winrt::com_ptr<IDWriteFontCollection> fontCollection;
		const HRESULT hrCollection = pfm->pTextFormat->GetFontCollection(fontCollection.put());
		complete &= SUCCEEDED(hrCollection);
		if (SUCCEEDED(hrCollection)) {
			complete &= SUCCEEDED(textLayout->SetFontCollection(fontCollection.get(), fontRange));
		}

		bytePosition = runEnd;
		layoutPosition += units;
	}

	if (!numRepresentations && !numTabs) return complete;
	layoutPosition = 0;
	for (size_t bytePosition = 0; bytePosition < screenLine->Length();) {
		const unsigned char uch = screenLine->Text()[bytePosition];
		const unsigned int byteCount = UTF8BytesOfLead[uch];
		const UINT32 codeUnits = UTF16LengthFromUTF8ByteCount(byteCount);
		const DWRITE_TEXT_RANGE textRange = { layoutPosition, codeUnits };

		XYPOSITION representationWidth = screenLine->RepresentationWidth(bytePosition);
		if ((representationWidth == 0.0f) && (screenLine->Text()[bytePosition] == '\t')) {
			D2D1_POINT_2F realPt {};
			DWRITE_HIT_TEST_METRICS realCaretMetrics {};
			complete &= SUCCEEDED(textLayout->HitTestTextPosition(
				layoutPosition,
				false, // trailing if false, else leading edge
				&realPt.x,
				&realPt.y,
				&realCaretMetrics
			));

			const XYPOSITION nextTab = screenLine->TabPositionAfter(realPt.x);
			representationWidth = nextTab - realPt.x;
		}
		if (representationWidth > 0.0f) {
			blobs.emplace_back(representationWidth);
			complete &= SUCCEEDED(textLayout->SetInlineObject(&blobs.back(), textRange));
		};

		bytePosition += byteCount;
		layoutPosition += codeUnits;
	}
	return complete;
}

/* Convert to a wide character string and replace tabs with X to stop DirectWrite tab expansion */

std::wstring ScreenLineLayout::ReplaceRepresentation(std::string_view text) {
	const TextWide wideText(text, CpUtf8);
	std::wstring ws(wideText.buffer, wideText.tlen);
	std::replace(ws.begin(), ws.end(), L'\t', L'X');
	return ws;
}

// Finds the position in the wide character version of the text.

UINT32 ScreenLineLayout::GetPositionInLayout(size_t position) const {
	return static_cast<UINT32>(positions.Utf16Position(position));
}

ScreenLineLayout::ScreenLineLayout(const IScreenLine *screenLine) {
	NOTEPADS_EDITOR_TRACE(screenLayoutTrace, ScreenLineLayoutCreate);
	// If the text is empty, then no need to go through this function
	if (!screenLine || !screenLine->Length())
		return;

	text = screenLine->Text();
	positions = Utf8PositionIndex(text);

	// Get textFormat
	const FontDirectWrite *pfm = FontDirectWrite::Cast(screenLine->FontOfPosition(0));
	if (!pfm->pTextFormat) {
		return;
	}

	// Convert the string to wstring and replace the original control characters with their representative chars.
	buffer = ReplaceRepresentation(screenLine->Text());

	// Retain only fully configured layouts, while preserving the current
	// query's fallback behavior after a creation or typography failure.
	textLayout.attach(CreateDrawingTextLayout(pIDWriteFactory, pfm->pTextFormat.get(), buffer,
		static_cast<FLOAT>(screenLine->Width()),
		static_cast<FLOAT>(screenLine->Height()), &cacheable).Detach());
	if (!textLayout) {
		return;
	}

	// Fill the textLayout chars with their own formats
	cacheable &= FillTextLayoutFormats(screenLine, textLayout.get(), blobs);
}

// Get the position from the provided x

size_t ScreenLineLayout::PositionFromX(XYPOSITION xDistance, bool charPosition) {
	if (!textLayout) {
		return 0;
	}

	// Returns the text position corresponding to the mouse x,y.
	// If hitting the trailing side of a cluster, return the
	// leading edge of the following text position.

	BOOL isTrailingHit = FALSE;
	BOOL isInside = FALSE;
	DWRITE_HIT_TEST_METRICS caretMetrics {};

	textLayout->HitTestPoint(
		static_cast<FLOAT>(xDistance),
		0.0f,
		&isTrailingHit,
		&isInside,
		&caretMetrics
	);

	DWRITE_HIT_TEST_METRICS hitTestMetrics {};
	if (isTrailingHit) {
		FLOAT caretX = 0.0f;
		FLOAT caretY = 0.0f;

		// Uses hit-testing to align the current caret position to a whole cluster,
		// rather than residing in the middle of a base character + diacritic,
		// surrogate pair, or character + UVS.

		// Align the caret to the nearest whole cluster.
		textLayout->HitTestTextPosition(
			caretMetrics.textPosition,
			false,
			&caretX,
			&caretY,
			&hitTestMetrics
		);
	}

	size_t pos;
	if (charPosition) {
		pos = isTrailingHit ? hitTestMetrics.textPosition : caretMetrics.textPosition;
	} else {
		pos = isTrailingHit ? static_cast<size_t>(hitTestMetrics.textPosition) + hitTestMetrics.length : caretMetrics.textPosition;
	}

	// Get the character position in original string
	return positions.BytePosition(pos);
}

// Finds the point of the caret position

XYPOSITION ScreenLineLayout::XFromPosition(size_t caretPosition) {
	if (!textLayout) {
		return 0.0;
	}
	// Convert byte positions to wchar_t positions
	const UINT32 position = GetPositionInLayout(caretPosition);

	// Translate text character offset to point x,y.
	DWRITE_HIT_TEST_METRICS caretMetrics {};
	D2D1_POINT_2F pt {};

	textLayout->HitTestTextPosition(
		position,
		false, // trailing if false, else leading edge
		&pt.x,
		&pt.y,
		&caretMetrics
	);

	return pt.x;
}

// Find the selection range rectangles

std::vector<Interval> ScreenLineLayout::FindRangeIntervals(size_t start, size_t end) {
	std::vector<Interval> ret;

	if (!textLayout || (start == end)) {
		return ret;
	}

	// Convert byte positions to wchar_t positions
	const UINT32 startPos = GetPositionInLayout(start);
	const UINT32 endPos = GetPositionInLayout(end);

	// Find selection range length
	const UINT32 rangeLength = (endPos > startPos) ? (endPos - startPos) : (startPos - endPos);

	// Determine actual number of hit-test ranges
	UINT32 hitTestCount = 2;	// Simple selection often produces just 2 hits

	// First try with 2 elements and if more needed, allocate.
	std::vector<DWRITE_HIT_TEST_METRICS> hitTestMetrics(hitTestCount);
	textLayout->HitTestTextRange(
		startPos,
		rangeLength,
		0, // x
		0, // y
		hitTestMetrics.data(),
		hitTestCount,
		&hitTestCount
	);

	if (hitTestCount == 0) {
		return ret;
	}

	if (hitTestMetrics.size() < hitTestCount) {
		// Allocate enough room to return all hit-test metrics.
		hitTestMetrics.resize(hitTestCount);
		textLayout->HitTestTextRange(
			startPos,
			rangeLength,
			0, // x
			0, // y
			hitTestMetrics.data(),
			hitTestCount,
			&hitTestCount
		);
	}

	// Get the selection ranges behind the text.

	for (size_t i = 0; i < hitTestCount; ++i) {
		// Store selection rectangle
		const DWRITE_HIT_TEST_METRICS &htm = hitTestMetrics[i];
		const Interval selectionInterval { htm.left, htm.left + htm.width };
		ret.push_back(selectionInterval);
	}

	return ret;
}

class ParagraphScreenLineLayout final : public IScreenLineLayout {
	std::shared_ptr<IParagraphLayout> paragraph;
	size_t start;
	ParagraphLine line;
public:
	explicit ParagraphScreenLineLayout(const IScreenLine *screenLine) :
		paragraph(screenLine->Paragraph()), start(screenLine->ParagraphStart()),
		line(paragraph->Lines()[screenLine->ParagraphLine()]) {}
	bool IsCacheable() const noexcept override { return true; }
	size_t PositionFromX(XYPOSITION x, bool charPosition) override {
		const auto hit = paragraph->HitTest(static_cast<float>(x), line.top + line.height / 2, charPosition);
		return std::clamp(hit.position, start, start + line.length) - start;
	}
	XYPOSITION XFromPosition(size_t position) override {
		return paragraph->CaretPoint({ start + position, position == line.length && position != 0 }).x;
	}
	std::vector<Interval> FindRangeIntervals(size_t first, size_t last) override {
		std::vector<Interval> result;
		for (const auto &rect : paragraph->RangeRectangles(start + first, start + last))
			if (std::abs(rect.top - line.top) < 0.5f)
				result.emplace_back(rect.left, rect.left + rect.width);
		return result;
	}
};

std::unique_ptr<IScreenLineLayout> SurfaceD2D::Layout(const IScreenLine *screenLine) {
	if (screenLine->Paragraph())
		return std::make_unique<ParagraphScreenLineLayout>(screenLine);
	return std::make_unique<ScreenLineLayout>(screenLine);
}

bool SurfaceD2D::NeedsParagraphLayout(std::string_view text) const {
	return DirectWriteParagraph::NeedsLayout(text);
}

std::shared_ptr<IParagraphLayout> SurfaceD2D::LayoutParagraph(const IScreenLine *line, bool rightToLeft, Wrap wrap,
	XYPOSITION leadingPadding, XYPOSITION trailingPadding, std::shared_ptr<const ParagraphRunCache> *reuse, bool uniformText) {
	std::vector<ParagraphFontRun> fonts;
	std::vector<ParagraphRepresentation> representations;
	const auto text = line->Text();
	if (!uniformText) {
		for (size_t start = 0; start < text.size();) {
			const Font *font = line->FontOfPosition(start);
			size_t end = start + UTF8DrawBytes(text.data() + start, static_cast<int>(text.size() - start));
			while (end < text.size() && line->FontOfPosition(end) == font)
				end += UTF8DrawBytes(text.data() + end, static_cast<int>(text.size() - end));
			fonts.push_back({ start, end - start, FontDirectWrite::Cast(font)->pTextFormat.get() });
			start = end;
		}
		for (size_t i = 0; i < text.size();) {
			const size_t count = UTF8DrawBytes(text.data() + i, static_cast<int>(text.size() - i));
			if (const auto width = line->RepresentationWidth(i); width > 0 && text[i] != '\t')
				representations.push_back({ i, count, static_cast<float>(width) });
			i += count;
		}
	}
	const ParagraphOptions options{ static_cast<float>(line->Width()), static_cast<float>(line->Height()),
		static_cast<float>(line->Baseline()), static_cast<float>(line->TabWidth()), rightToLeft,
		wrap == Wrap::None ? ParagraphWrap::None : wrap == Wrap::Char ? ParagraphWrap::Character : ParagraphWrap::Word,
		static_cast<float>(leadingPadding), static_cast<float>(trailingPadding) };
	auto paragraph = std::make_shared<DirectWriteParagraph>(pIDWriteFactory, text,
		FontDirectWrite::Cast(line->FontOfPosition(0))->pTextFormat.get(), fonts, representations, options, reuse);
	winrt::check_hresult(paragraph->Status());
	return paragraph;
}

void SurfaceD2D::DrawParagraph(IParagraphLayout &paragraphLayout, size_t line, const Font *font, Point origin, PRectangle clip,
	const std::vector<ParagraphColourRun> &colours) {
	if (!pRenderTarget || colours.empty()) return;
	// Surface::LayoutParagraph creates this backend's immutable layout.
	auto &paragraph = static_cast<DirectWriteParagraph &>(paragraphLayout);
	if (line >= paragraph.Lines().size()) winrt::throw_hresult(E_INVALIDARG);
	const auto &paragraphLine = paragraph.Lines()[line];
	const UINT32 rowStart = paragraph.Utf16Position(paragraphLine.start);
	const DWRITE_TEXT_RANGE row{rowStart,
		paragraph.Utf16Position(paragraphLine.start + paragraphLine.length) - rowStart};
	SetFontQuality(FontDirectWrite::Cast(font)->extraFontFlag);
	auto *layout = paragraph.Layout();
	origin.x += paragraph.DrawOriginX();
	const auto draw = [&](ID2D1Brush *brush, std::span<const ParagraphBrushRun> foreground = {}) {
		if (layout) return DrawParagraphTextClipped(pIDWriteFactory, pRenderTarget.get(), layout,
			DPointFromPoint(origin), RectangleFromPRectangle(clip), brush, d2dDrawTextOptions, &row, foreground);
		return DrawParagraphGlyphRunsClipped(pIDWriteFactory, pRenderTarget.get(), paragraph.GlyphRuns(),
			paragraphLine.baseline, DPointFromPoint(origin), RectangleFromPRectangle(clip), brush, d2dDrawTextOptions, foreground);
	};
	if (colours.size() == 1) {
		// The renderer filters to this display row. A single foreground needs no
		// range effects: changing effects invalidates DirectWrite's cached runs
		// even when the shaping and the actual colour remain unchanged.
		D2DPenColourAlpha(colours.front().colour);
		winrt::check_hresult(draw(pBrush.get()));
		return;
	}
	// Brushes and their UTF-16 spans live only for this draw. Keeping the cached
	// layout immutable preserves shaping and avoids a full reanalysis per colour
	// change, including selection changes inside ligatures and emoji sequences.
	std::map<int, winrt::com_ptr<ID2D1SolidColorBrush>> brushes;
	std::vector<ParagraphBrushRun> foreground;
	foreground.reserve(colours.size());
	for (const auto &run : colours) {
		const auto start = paragraph.Utf16Position(run.start);
		const auto end = paragraph.Utf16Position(run.start + run.length);
		// Byte-based styles can split a UTF-8 scalar. Only a segment reaching
		// its next boundary covers a UTF-16 character, just as with range effects.
		if (start == end) continue;
		auto &brush = brushes[run.colour.AsInteger()];
		if (!brush)
			winrt::check_hresult(pRenderTarget->CreateSolidColorBrush(ColorFromColourAlpha(run.colour), brush.put()));
		foreground.push_back({{start, end - start}, brush.get()});
	}
	if (foreground.empty()) return;
	winrt::check_hresult(draw(foreground.front().brush, foreground));
}

void SurfaceD2D::DrawTextCommon(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text, int codePageOverride, UINT fuOptions) {
	const FontDirectWrite *pfm = FontDirectWrite::Cast(font_);
	if (pfm->pTextFormat && pRenderTarget && pBrush) {
		// Use Unicode calls
		const int codePageDraw = codePageOverride ? codePageOverride : pfm->CodePageText(mode.codePage);
		if (textPrefetch && (codePageDraw != CpUtf8 || text.size() > 4096 ||
			!std::any_of(text.begin(), text.end(), [](unsigned char ch) { return ch >= 0xF0 && ch <= 0xF4; }))) return;
		const TextWide tbuf(text, codePageDraw);
		if (!pfm->drawingLayouts) {
			pfm->drawingLayouts = std::make_unique<DirectWriteTextLayoutCache>(pIDWriteFactory, pfm->pTextFormat.get());
		}
		// Only prefetch needs a size-specific layout. A previous emoji can
		// leave a pixel cache on the font even for unrelated long lines.
		const bool supplementary = !textPrefetch && d2dDrawTextOptions == D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT &&
			(pfm->drawingPixels || (codePageDraw == CpUtf8 && text.find('\xf0') != std::string_view::npos)) &&
			std::any_of(tbuf.AsView().begin(), tbuf.AsView().end(),
				[](wchar_t ch) { return ch >= 0xD800 && ch <= 0xDBFF; });
		bool fullyConfigured = false;
		const auto pTextLayout = pfm->drawingLayouts->Get(tbuf.AsView(),
			static_cast<FLOAT>(rc.Width()), static_cast<FLOAT>(rc.Height()), &fullyConfigured,
			textPrefetch ? nullptr : prefixLayouts.get(),
			textPrefetch ? LayoutUse::ExactBounds : LayoutUse::ExternalClip, textPrefetch ? nullptr : &drawingLayoutMisses);

		SetFontQuality(pfm->extraFontFlag);
		if (textPrefetch) {
			if (pTextLayout && fullyConfigured && d2dDrawTextOptions == D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT) {
				if (!pfm->drawingPixels) pfm->drawingPixels = std::make_unique<DirectWriteAsyncTextCache>();
				pfm->drawingPixels->Request(pRenderTarget.get(), pTextLayout.Get(), pBrush.get(),
					DPointFromPoint(Point(rc.left, ybase - pfm->yAscent)), tbuf.AsView().size(), tbuf.AsView());
			}
			return;
		}
		// The colour renderer may report a callback failure. Balance this
		// local clip even when drawing or cache allocation throws.
		struct TextClip {
			SurfaceD2D *surface;
			~TextClip() { if (surface) surface->PopClip(); }
		};
		if (fuOptions & ETO_CLIPPED) SetClip(rc);
		const TextClip clip{(fuOptions & ETO_CLIPPED) ? this : nullptr};

		if (pTextLayout) {
			const D2D1_POINT_2F origin = DPointFromPoint(Point(rc.left, ybase - pfm->yAscent));
			if (!supplementary || !fullyConfigured) {
				pRenderTarget->DrawTextLayout(origin, pTextLayout.Get(), pBrush.get(), d2dDrawTextOptions);
			} else if (!pfm->drawingPixels ||
				!pfm->drawingPixels->Draw(pRenderTarget.get(), pTextLayout.Get(), pBrush.get(), origin, tbuf.AsView(),
					D2D1::SizeF(static_cast<float>(rc.Width()), static_cast<float>(rc.Height())))) {
				if (!pfm->paintGlyphs) pfm->paintGlyphs.reset(new (std::nothrow) PaintGlyphCache{});
				if (pfm->paintGlyphs)
					winrt::check_hresult(DrawColorTextLayout(pIDWriteFactory, pRenderTarget.get(), pTextLayout.Get(),
						origin, pBrush.get(), d2dDrawTextOptions, *pfm->paintGlyphs));
				else
					pRenderTarget->DrawTextLayout(origin, pTextLayout.Get(), pBrush.get(), d2dDrawTextOptions);
			}
		}
	}
}

void SurfaceD2D::DrawTextNoClip(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text,
	ColourRGBA fore, ColourRGBA back) {
	if (pRenderTarget) {
		FillRectangleAligned(rc, back);
		D2DPenColourAlpha(fore);
		DrawTextCommon(rc, font_, ybase, text, 0, ETO_OPAQUE);
	}
}

void SurfaceD2D::DrawTextClipped(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text,
	ColourRGBA fore, ColourRGBA back) {
	if (pRenderTarget) {
		FillRectangleAligned(rc, back);
		D2DPenColourAlpha(fore);
		DrawTextCommon(rc, font_, ybase, text, 0, ETO_OPAQUE | ETO_CLIPPED);
	}
}

void SurfaceD2D::DrawTextTransparent(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text,
	ColourRGBA fore) {
	// Avoid drawing spaces in transparent mode
	for (const char ch : text) {
		if (ch != ' ') {
			if (pRenderTarget) {
				D2DPenColourAlpha(fore);
				DrawTextCommon(rc, font_, ybase, text, 0, 0);
			}
			return;
		}
	}
}

HRESULT MeasurePositions(TextPositions &poses, const TextWide &tbuf, IDWriteTextFormat *pTextFormat,
	IDWriteFactory *factory = pIDWriteFactory, IDWriteTypography *typography = nullptr, bool strict = false,
	DirectWritePrefixLayouts *prefixes = nullptr, DirectWriteTextLayoutCache *drawn = nullptr) {
	if (!pTextFormat) {
		// Unexpected failure like no access to DirectWrite so give up.
		return E_FAIL;
	}

	// Initialize poses for safety.
	std::fill(poses.buffer, poses.buffer + tbuf.tlen, 0.0f);
	// Create a layout
	bool configured = false;
	constexpr float width = 10000.0f, height = 1000.0f;
	Microsoft::WRL::ComPtr<IDWriteTextLayout> pTextLayout;
	if (drawn) pTextLayout = drawn->FindMeasured(tbuf.AsView(), width, height);
	// Do not give Take() mutable access to a shared drawing layout.
	if (pTextLayout) {
		NOTEPADS_EDITOR_TRACE(reuseTrace, ReuseMeasurement);
	} else {
		if (drawn && !typography) typography = drawn->Typography();
		pTextLayout = CreateDrawingTextLayout(factory, pTextFormat, tbuf.AsView(), width, height, &configured, typography);
	}
	if (!pTextLayout || (strict && !configured)) {
		return E_FAIL;
	}
	VarBuffer<DWRITE_CLUSTER_METRICS, stackBufferLength> cm(tbuf.tlen);
	UINT32 count = 0;
	const HRESULT hrGetCluster = pTextLayout->GetClusterMetrics(cm.buffer, tbuf.tlen, &count);
	if (!SUCCEEDED(hrGetCluster)) {
		return hrGetCluster;
	}
	const DWRITE_CLUSTER_METRICS * const clusterMetrics = cm.buffer;
	// A cluster may be more than one WCHAR, such as for "ffi" which is a ligature in the Candara font
	XYPOSITION position = 0.0;
	int ti=0;
	for (unsigned int ci=0; ci<count; ci++) {
		for (unsigned int inCluster=0; inCluster<clusterMetrics[ci].length; inCluster++) {
			const float proportion = static_cast<float>(inCluster + 1) / clusterMetrics[ci].length;
			poses.buffer[ti++] = position + clusterMetrics[ci].width * proportion;
		}
		position += clusterMetrics[ci].width;
	}
	PLATFORM_ASSERT(ti == tbuf.tlen);
	if (prefixes && configured)
		prefixes->Remember(pTextFormat, tbuf.AsView(), std::move(pTextLayout));
	return S_OK;
}

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
void BenchmarkTextWidthsImpl(const Font *font, const std::vector<std::string> &segments,
	unsigned int threads, bool reuseTypography, uint64_t *results) {
	using namespace ::Notepads::Editor::Diagnostics;
	winrt::com_ptr<IDWriteFactory> factory;
	factory.copy_from(pIDWriteFactory);
	auto format = FontDirectWrite::Cast(font)->pTextFormat;
	std::vector<double> checksums(segments.size());
	std::atomic<size_t> next{};
	std::atomic<uint64_t> cpu{}, cycles{};
	uint64_t start{}, end{};
	UiTrace::Tick(start);
	std::vector<std::future<void>> futures;
	for (unsigned int thread = 0; thread < threads; ++thread) {
		futures.push_back(std::async(std::launch::async, [&] {
			winrt::check_hresult(CoInitializeEx(nullptr, COINIT_MULTITHREADED));
			try {
				{
					const auto cpuStart = UiTrace::ThreadCpu();
					const auto cyclesStart = UiTrace::ThreadCycles();
					auto typography = reuseTypography ? CreateTextTypography(factory.get()) : nullptr;
					if (reuseTypography && !typography) winrt::throw_hresult(E_FAIL);
					for (;;) {
						const auto index = next.fetch_add(1);
						if (index >= segments.size()) break;
						const TextWide text(segments[index], CpUtf8);
						TextPositions positions(text.tlen);
						winrt::check_hresult(MeasurePositions(positions, text, format.get(), factory.get(), typography.Get()));
						checksums[index] = positions.buffer[text.tlen - 1];
					}
					cpu.fetch_add(UiTrace::ThreadCpu() - cpuStart);
					cycles.fetch_add(UiTrace::ThreadCycles() - cyclesStart);
				}
			} catch (...) {
				CoUninitialize();
				throw;
			}
			CoUninitialize();
		}));
	}
	for (auto &future : futures) future.get();
	UiTrace::Tick(end);
	double checksum = 0;
	for (const auto value : checksums) checksum += value;
	results[0] = end - start;
	results[1] = cpu.load();
	results[2] = cycles.load();
	std::memcpy(&results[3], &checksum, sizeof(checksum));
}
#endif

void SurfaceD2D::MeasureWidths(const Font *font_, std::string_view text, XYPOSITION *positions) {
	const FontDirectWrite *pfm = FontDirectWrite::Cast(font_);
	const int codePageText = pfm->CodePageText(mode.codePage);
	const TextWide tbuf(text, codePageText);
	TextPositions poses(tbuf.tlen);
	if (FAILED(MeasurePositions(poses, tbuf, pfm->pTextFormat.get()))) {
		return;
	}
	if (codePageText == CpUtf8) {
		// Map the widths given for UTF-16 characters back onto the UTF-8 input string
		size_t i = 0;
		for (int ui = 0; ui < tbuf.tlen; ui++) {
			const unsigned char uch = text[i];
			const unsigned int byteCount = UTF8BytesOfLead[uch];
			if (byteCount == 4) {	// Non-BMP
				ui++;
			}
			for (unsigned int bytePos=0; (bytePos<byteCount) && (i<text.length()) && (ui<tbuf.tlen); bytePos++) {
				positions[i++] = poses.buffer[ui];
			}
		}
		const XYPOSITION lastPos = (i > 0) ? positions[i - 1] : 0.0;
		while (i<text.length()) {
			positions[i++] = lastPos;
		}
	} else if (!IsDBCSCodePage(codePageText)) {

		// One char per position
		PLATFORM_ASSERT(text.length() == static_cast<size_t>(tbuf.tlen));
		for (int kk=0; kk<tbuf.tlen; kk++) {
			positions[kk] = poses.buffer[kk];
		}

	} else {

		// May be one or two bytes per position
		int ui = 0;
		for (size_t i=0; i<text.length() && ui<tbuf.tlen;) {
			positions[i] = poses.buffer[ui];
			if (DBCSIsLeadByte(codePageText, text[i])) {
				positions[i+1] = poses.buffer[ui];
				i += 2;
			} else {
				i++;
			}

			ui++;
		}
	}
}

XYPOSITION SurfaceD2D::WidthText(const Font *font_, std::string_view text) {
	FLOAT width = 1.0;
	const FontDirectWrite *pfm = FontDirectWrite::Cast(font_);
	if (pfm->pTextFormat) {
		const TextWide tbuf(text, pfm->CodePageText(mode.codePage));
		const bool number = pRenderTarget && !text.empty() && text.size() <= DirectWriteTextWidthCache::MaximumEntryUnits &&
			std::all_of(text.begin(), text.end(), [](char ch) { return ch >= '0' && ch <= '9'; });
		width = pfm->TextWidth(tbuf.AsView(), number ? PaintPrefixes() : nullptr);
	}
	return width;
}

void SurfaceD2D::DrawTextNoClipUTF8(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text,
	ColourRGBA fore, ColourRGBA back) {
	if (pRenderTarget) {
		FillRectangleAligned(rc, back);
		D2DPenColourAlpha(fore);
		DrawTextCommon(rc, font_, ybase, text, CpUtf8, ETO_OPAQUE);
	}
}

void SurfaceD2D::DrawTextClippedUTF8(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text,
	ColourRGBA fore, ColourRGBA back) {
	if (pRenderTarget) {
		FillRectangleAligned(rc, back);
		D2DPenColourAlpha(fore);
		DrawTextCommon(rc, font_, ybase, text, CpUtf8, ETO_OPAQUE | ETO_CLIPPED);
	}
}

void SurfaceD2D::DrawTextTransparentUTF8(PRectangle rc, const Font *font_, XYPOSITION ybase, std::string_view text,
	ColourRGBA fore) {
	// Avoid drawing spaces in transparent mode
	for (const char ch : text) {
		if (ch != ' ') {
			if (pRenderTarget) {
				D2DPenColourAlpha(fore);
				DrawTextCommon(rc, font_, ybase, text, CpUtf8, 0);
			}
			return;
		}
	}
}

HRESULT MeasureUtf8Widths(IDWriteFactory *factory, IDWriteTextFormat *format, IDWriteTypography *typography,
	std::string_view text, XYPOSITION *positions, bool strict, DirectWritePrefixLayouts *prefixes = nullptr,
	DirectWriteTextLayoutCache *drawn = nullptr) {
	const TextWide tbuf(text, CpUtf8);
	TextPositions poses(tbuf.tlen);
	const auto measured = MeasurePositions(poses, tbuf, format, factory, typography, strict, prefixes, drawn);
	if (FAILED(measured)) return measured;
	// Map the widths given for UTF-16 characters back onto the UTF-8 input string
	size_t i = 0;
	for (int ui = 0; ui < tbuf.tlen; ui++) {
		const unsigned char uch = text[i];
		const unsigned int byteCount = UTF8BytesOfLead[uch];
		if (byteCount == 4) {	// Non-BMP
			ui++;
			PLATFORM_ASSERT(ui < tbuf.tlen);
		}
		for (unsigned int bytePos=0; (bytePos<byteCount) && (i<text.length()) && (ui < tbuf.tlen); bytePos++) {
			positions[i++] = poses.buffer[ui];
		}
	}
	const XYPOSITION lastPos = (i > 0) ? positions[i - 1] : 0.0;
	while (i < text.length()) {
		positions[i++] = lastPos;
	}
	return S_OK;
}

void SurfaceD2D::MeasureWidthsUTF8(const Font *font_, std::string_view text, XYPOSITION *positions) {
	// On failure the output still contains the previous run's scratch
	// widths. Propagate the error before the caller can retain them.
	winrt::check_hresult(MeasureUtf8Widths(pIDWriteFactory, FontDirectWrite::Cast(font_)->pTextFormat.get(), nullptr,
		text, positions, false));
}

DirectWritePrefixLayouts *SurfaceD2D::PaintPrefixes() noexcept {
	if (!prefixLayouts && pRenderTarget)
		prefixLayouts.reset(new (std::nothrow) DirectWritePrefixLayouts(pIDWriteFactory));
	return prefixLayouts.get();
}

void SurfaceD2D::MeasurePrefixWidthsUTF8(const Font *font_, std::string_view text, XYPOSITION *positions) {
	const auto font = FontDirectWrite::Cast(font_);
	auto prefixes = PaintPrefixes();
	winrt::check_hresult(MeasureUtf8Widths(pIDWriteFactory, font->pTextFormat.get(), nullptr,
		text, positions, false, prefixes, prefixes ? font->drawingLayouts.get() : nullptr));
}

std::shared_ptr<IBackgroundLineService> SurfaceD2D::CreateBackgroundLineService() {
	return std::make_shared<DirectWriteLineLayoutService>(pIDWriteFactory,
		[](const Font *font) { return FontDirectWrite::Cast(font)->pTextFormat.get(); },
		[](IDWriteFactory *factory, IDWriteTextFormat *format, IDWriteTypography *typography,
			std::string_view text, XYPOSITION *positions, DirectWritePrefixLayouts *prefixes) {
			return MeasureUtf8Widths(factory, format, typography, text, positions, true, prefixes);
		});
}

XYPOSITION SurfaceD2D::WidthTextUTF8(const Font * font_, std::string_view text) {
	FLOAT width = 1.0;
	const FontDirectWrite *pfm = FontDirectWrite::Cast(font_);
	if (pfm->pTextFormat) {
		const TextWide tbuf(text, CpUtf8);
		width = pfm->TextWidth(tbuf.AsView());
	}
	return width;
}

XYPOSITION SurfaceD2D::Ascent(const Font *font_) {
	const FontDirectWrite *pfm = FontDirectWrite::Cast(font_);
	return std::ceil(pfm->yAscent);
}

XYPOSITION SurfaceD2D::Descent(const Font *font_) {
	const FontDirectWrite *pfm = FontDirectWrite::Cast(font_);
	return std::ceil(pfm->yDescent);
}

XYPOSITION SurfaceD2D::InternalLeading(const Font *font_) {
	const FontDirectWrite *pfm = FontDirectWrite::Cast(font_);
	return std::floor(pfm->yInternalLeading);
}

XYPOSITION SurfaceD2D::Height(const Font *font_) {
	const FontDirectWrite *pfm = FontDirectWrite::Cast(font_);
	return std::ceil(pfm->yAscent) + std::ceil(pfm->yDescent);
}

XYPOSITION SurfaceD2D::AverageCharWidth(const Font *font_) {
	FLOAT width = 1.0;
	const FontDirectWrite *pfm = FontDirectWrite::Cast(font_);
	if (pfm->pTextFormat) {
		// Create a layout
		static constexpr std::wstring_view wsvAllAlpha = L"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
		if (TextLayout pTextLayout = LayoutCreate(wsvAllAlpha, pfm->pTextFormat.get())) {
			DWRITE_TEXT_METRICS textMetrics;
			if (SUCCEEDED(pTextLayout->GetMetrics(&textMetrics)))
				width = textMetrics.width / wsvAllAlpha.length();
		}
	}
	return width;
}

void SurfaceD2D::SetClip(PRectangle rc) {
	if (pRenderTarget) {
		const D2D1_RECT_F rcClip = RectangleFromPRectangle(rc);
		pRenderTarget->PushAxisAlignedClip(rcClip, D2D1_ANTIALIAS_MODE_ALIASED);
		clipsActive++;
	}
}

void SurfaceD2D::PopClip() {
	if (pRenderTarget) {
		PLATFORM_ASSERT(clipsActive > 0);
		pRenderTarget->PopAxisAlignedClip();
		clipsActive--;
	}
}

void SurfaceD2D::FlushCachedState() {
}

void SurfaceD2D::FlushDrawing() {
	if (pRenderTarget) {
		pRenderTarget->Flush();
	}
}

WindowID SurfaceD2D::GetWindowId() const
{
	return windowId;
}

#endif

}

namespace Scintilla::Internal {

#if defined(USE_D2D)
DirectWritePrefixLayouts *PaintPrefixes(Surface *surface) noexcept {
	const auto drawing = dynamic_cast<SurfaceD2D *>(surface);
	return drawing ? drawing->PaintPrefixes() : nullptr;
}

IDWriteFactory1 *pIDWriteFactory = nullptr;
ID2D1Factory1 *pD2DFactory = nullptr;

bool LoadD2D() noexcept {
	static std::once_flag once;
	try {
		std::call_once(once, LoadD2DOnce);
	}
	catch (...) {
		// ignore
	}
	return pIDWriteFactory && pD2DFactory;
}

void ReleaseD2D() noexcept {
	ReleaseUnknown(pIDWriteFactory);
	ReleaseUnknown(pD2DFactory);
	ReleaseLibrary(hDLLDWrite);
	ReleaseLibrary(hDLLD3D);
	ReleaseLibrary(hDLLD2D);
}

BrushSolid BrushSolidCreate(ID2D1RenderTarget *pTarget, COLORREF colour) noexcept {
	BrushSolid brush;
	const D2D_COLOR_F col = ColorFromColourAlpha(ColourRGBA::FromRGB(colour));
	if (FAILED(pTarget->CreateSolidColorBrush(col, brush.put()))) {
		return {};
	}
	return brush;
}

Geometry GeometryCreate() noexcept {
	Geometry geometry;
	if (FAILED(pD2DFactory->CreatePathGeometry(geometry.put()))) {
		return {};
	}
	return geometry;
}

GeometrySink GeometrySinkCreate(ID2D1PathGeometry *geometry) noexcept {
	GeometrySink sink;
	if (FAILED(geometry->Open(sink.put()))) {
		return {};
	}
	return sink;
}

StrokeStyle StrokeStyleCreate(const D2D1_STROKE_STYLE_PROPERTIES &strokeStyleProperties) noexcept {
	StrokeStyle strokeStyle;
	const HRESULT hr = pD2DFactory->CreateStrokeStyle(
		strokeStyleProperties, nullptr, 0, strokeStyle.put());
	if (FAILED(hr)) {
		return {};
	}
	return strokeStyle;
}

TextLayout LayoutCreate(std::wstring_view wsv, IDWriteTextFormat *pTextFormat, FLOAT maxWidth, FLOAT maxHeight) noexcept {
	TextLayout layout;
	layout.attach(CreateDrawingTextLayout(pIDWriteFactory, pTextFormat, wsv, maxWidth, maxHeight).Detach());
	return layout;
}

#endif

std::shared_ptr<Font> GetChevronFontFromSurface(Surface const &surface, XYPOSITION size)
{
	// Use presence of UniversalApiContract v14 as a rough proxy of whether Fluent icons are installed
	static const auto useNewIcons = winrt::Windows::Foundation::Metadata::ApiInformation::IsApiContractPresent(L"Windows.Foundation.UniversalApiContract", 14);

	const auto &surfaceD2D{ static_cast<SurfaceD2D const &>(surface) };
	const auto wid{ surfaceD2D.GetWindowId() };
	if (!wid)
	{
		const FontParameters fp{ useNewIcons ? "Segoe Fluent Icons" : "Segoe MDL2 Assets", size };
		return Font::Allocate(fp);
	}

	const auto wrapper{ static_cast<WinUIEditor::Wrapper *>(wid) };

	if (!wrapper->chevronFont || wrapper->chevronFontSize != size)
	{
		const FontParameters fp{ useNewIcons ? "Segoe Fluent Icons" : "Segoe MDL2 Assets", size };
		wrapper->chevronFont = Font::Allocate(fp);
		wrapper->chevronFontSize = size;
	}

	return wrapper->chevronFont;
}

std::shared_ptr<Font> Font::Allocate(const FontParameters &fp) {
#if defined(USE_D2D)
	return std::make_shared<FontDirectWrite>(fp);
#endif
}

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
void BenchmarkTextWidths(const Font *font, const std::vector<std::string> &segments,
	unsigned int threads, bool reuseTypography, uint64_t *results) {
	BenchmarkTextWidthsImpl(font, segments, threads, reuseTypography, results);
}
unsigned ActiveBackgroundLayoutWorkers() noexcept { return DirectWriteLineLayoutService::ActiveWorkers(); }
void PauseBackgroundLayoutWorkers(bool pause) noexcept { DirectWriteLineLayoutService::PauseWorkers(pause); }
void FailFullBackgroundLayouts(uint32_t count) noexcept { DirectWriteLineLayoutService::FailFull(count); }
#endif

std::unique_ptr<Surface> Surface::Allocate([[maybe_unused]] Technology technology) {
#if defined(USE_D2D)
	return std::make_unique<SurfaceD2D>();
#endif
}

bool SetTextPrefetch(Surface *surface, bool enabled) noexcept {
#if defined(USE_D2D)
	if (auto *drawing = dynamic_cast<SurfaceD2D *>(surface)) {
		drawing->SetTextPrefetch(enabled);
		return true;
	}
#endif
	return false;
}

bool CanPrefetchSourceText() noexcept {
#if defined(USE_D2D)
	return DirectWriteAsyncTextCache::CanRequest();
#else
	return false;
#endif
}

}
