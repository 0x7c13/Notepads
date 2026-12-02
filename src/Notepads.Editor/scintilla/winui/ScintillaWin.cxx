// Scintilla source code edit control
/** @file ScintillaWin.cxx
 ** Windows specific subclass of ScintillaBase.
 **/
 // Copyright 1998-2003 by Neil Hodgson <neilh@scintilla.org>
 // The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include "pch.h"
#include "NativeSyntax.h"
#include "DisplayLineMap.h"
#include "TextStoreConversions.h"



#include <cstddef>
#include <cstdlib>
#include <cstdint>
#include <cassert>
#include <cstring>
#include <cstdio>
#include <cmath>
#include <climits>

#include <stdexcept>
#include <new>
#include <utility>
#include <string>
#include <string_view>
#include <vector>
#include <array>
#include <map>
#include <set>
#include <optional>
#include <algorithm>
#include <memory>
#include <chrono>
#include <mutex>
#ifdef _DEBUG
#include <barrier>
#include <latch>
#include <thread>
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
//#include <zmouse.h>
// WinUI Todo
#include <ole2.h>

#if !defined(DISABLE_D2D)
#define USE_D2D 1
#endif

#if defined(USE_D2D)
#include <d2d1_1.h>
#include <d3d11_1.h>
#include <dwrite_1.h>
#endif

#include "ScintillaTypes.h"
#include "ScintillaMessages.h"
#include "ScintillaStructures.h"
#include "ILoader.h"
#include "ILexer.h"

#include "Debugging.h"
#include "Geometry.h"
#include "Platform.h"

#include "CharacterType.h"
#include "CharacterCategoryMap.h"
#include "Position.h"
#include "UniqueString.h"
#include "SplitVector.h"
#include "Partitioning.h"
#include "RunStyles.h"
#include "ContractionState.h"
#include "CellBuffer.h"
#include "CallTip.h"
#include "KeyMap.h"
#include "Indicator.h"
#include "LineMarker.h"
#include "Style.h"
#include "ViewStyle.h"
#include "CharClassify.h"
#include "Decoration.h"
#include "CaseFolder.h"
#include "Document.h"
#include "UndoHistory.h"
#include "CaseConvert.h"
#include "UniConversion.h"
#include "DBCS.h"
#include "Selection.h"
#include "PositionCache.h"
#include "ParagraphLayout.h"
#include "EditModel.h"
#include "MarginView.h"
#include "EditView.h"
#include "Editor.h"
#include "ElapsedPeriod.h"

#include "AutoComplete.h"
#include "ScintillaBase.h"

#include "WinTypes.h"
#include "PlatWin.h"
#if defined(USE_D2D)
#include "SurfaceD2D.h"
#include "SurfaceDrawSession.h"
#endif
#include "ScintillaWin.h"

#include "NativeUiTrace.h"
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
// Explicit cdecl on every architecture. x86 aliases export only the stable
// undecorated ABI names; x64/ARM64 C exports already have those names.
#if defined(_M_IX86)
#pragma comment(linker, "/export:NotepadsEditorUiTraceStart=_NotepadsEditorUiTraceStart")
#pragma comment(linker, "/export:NotepadsEditorUiTraceStop=_NotepadsEditorUiTraceStop")
#pragma comment(linker, "/export:NotepadsEditorUiTraceDrain=_NotepadsEditorUiTraceDrain")
#pragma comment(linker, "/export:NotepadsEditorMeasureBenchmark=_NotepadsEditorMeasureBenchmark")
#pragma comment(linker, "/export:NotepadsEditorLayoutStatus=_NotepadsEditorLayoutStatus")
#pragma comment(linker, "/export:NotepadsEditorLeadingPaintState=_NotepadsEditorLeadingPaintState")
#pragma comment(linker, "/export:NotepadsEditorLastCorrectLinePaint=_NotepadsEditorLastCorrectLinePaint")
#pragma comment(linker, "/export:NotepadsEditorSnapshotCopyProgress=_NotepadsEditorSnapshotCopyProgress")
#pragma comment(linker, "/export:NotepadsEditorFullLayoutStarted=_NotepadsEditorFullLayoutStarted")
#pragma comment(linker, "/export:NotepadsEditorSnapshotCopyChunkLimit=_NotepadsEditorSnapshotCopyChunkLimit")
#pragma comment(linker, "/export:NotepadsEditorLayoutActivityState=_NotepadsEditorLayoutActivityState")
#pragma comment(linker, "/export:NotepadsEditorCompareBackgroundGeometry=_NotepadsEditorCompareBackgroundGeometry")
#pragma comment(linker, "/export:NotepadsEditorReferenceLineWidth=_NotepadsEditorReferenceLineWidth")
#pragma comment(linker, "/export:NotepadsEditorPauseLayoutWorkers=_NotepadsEditorPauseLayoutWorkers")
#pragma comment(linker, "/export:NotepadsEditorFailFullLayouts=_NotepadsEditorFailFullLayouts")
#pragma comment(linker, "/export:NotepadsEditorFailLayoutAdoptions=_NotepadsEditorFailLayoutAdoptions")
#pragma comment(linker, "/export:NotepadsEditorFailBackgroundStages=_NotepadsEditorFailBackgroundStages")
#pragma comment(linker, "/export:NotepadsEditorCompleteBetweenPaintPhases=_NotepadsEditorCompleteBetweenPaintPhases")
#pragma comment(linker, "/export:NotepadsEditorRunLayoutTick=_NotepadsEditorRunLayoutTick")
#define NOTEPADS_EDITOR_TRACE_EXPORT
#else
#define NOTEPADS_EDITOR_TRACE_EXPORT __declspec(dllexport)
#endif
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint32_t __cdecl NotepadsEditorUiTraceStart(
    uint32_t abi, uint64_t *generation, uint64_t *frequency) noexcept
{
    return ::Notepads::Editor::Diagnostics::UiTrace::Start(abi, generation, frequency);
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint32_t __cdecl NotepadsEditorUiTraceStop(
    uint32_t abi, uint64_t generation, uint64_t *words, uint32_t capacityWords,
    uint32_t *writtenWords, uint64_t *droppedScopes) noexcept
{
    return ::Notepads::Editor::Diagnostics::UiTrace::Read(abi, generation, words, capacityWords, writtenWords, droppedScopes, true);
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint32_t __cdecl NotepadsEditorUiTraceDrain(
    uint32_t abi, uint64_t generation, uint64_t *words, uint32_t capacityWords,
    uint32_t *writtenWords, uint64_t *droppedScopes) noexcept
{
    return ::Notepads::Editor::Diagnostics::UiTrace::Read(abi, generation, words, capacityWords, writtenWords, droppedScopes, false);
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint32_t __cdecl NotepadsEditorMeasureBenchmark(
	uint64_t editor, int64_t line, uint32_t threads, uint32_t reuseTypography, uint64_t *results) noexcept
{
	if (!editor || !results || threads < 1 || threads > 4) return ERROR_INVALID_PARAMETER;
	try {
		auto *instance = reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor);
		instance->BenchmarkLeadingLayout(line, threads, reuseTypography != 0, results);
		return ERROR_SUCCESS;
	} catch (...) { return ERROR_GEN_FAILURE; }
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint64_t __cdecl NotepadsEditorLayoutStatus(uint64_t editor) noexcept
{
	const auto *instance = reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor);
	const uint64_t pending = instance ? instance->PendingLeadingLayouts() : 0;
	return pending | (static_cast<uint64_t>(Scintilla::Internal::ActiveBackgroundLayoutWorkers()) << 32);
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint32_t __cdecl NotepadsEditorCompareBackgroundGeometry(
	uint64_t editor, int64_t line) noexcept
{
	if (!editor) return ERROR_INVALID_PARAMETER;
	try {
		return reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->CompareBackgroundGeometry(line) ?
			ERROR_SUCCESS : ERROR_INVALID_DATA;
	} catch (...) { return ERROR_GEN_FAILURE; }
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint32_t __cdecl NotepadsEditorLeadingPaintState(
	uint64_t editor, int64_t line) noexcept
{
	return editor ? reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->LeadingPaintState(line) : 0;
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint64_t __cdecl NotepadsEditorLastCorrectLinePaint(
	uint64_t editor, int64_t line) noexcept
{
	return editor ? reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->LastCorrectLinePaint(line) : 0;
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint64_t __cdecl NotepadsEditorSnapshotCopyProgress(
	uint64_t editor, int64_t line) noexcept
{
	return editor ? reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->SnapshotCopyProgress(line) : 0;
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint64_t __cdecl NotepadsEditorFullLayoutStarted(
	uint64_t editor, int64_t line) noexcept
{
	return editor ? reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->FullLayoutStarted(line) : 0;
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT void __cdecl NotepadsEditorSnapshotCopyChunkLimit(
	uint64_t editor, uint32_t limit) noexcept
{
	if (editor) reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->SnapshotCopyChunkLimit(limit);
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint32_t __cdecl NotepadsEditorReferenceLineWidth(
	uint64_t editor, int64_t line, uint32_t *width) noexcept
{
	if (!editor || !width) return ERROR_INVALID_PARAMETER;
	*width = 0;
	try {
		*width = reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->ReferenceLineWidth(line);
		return ERROR_SUCCESS;
	} catch (...) { return ERROR_GEN_FAILURE; }
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint64_t __cdecl NotepadsEditorLayoutActivityState(uint64_t editor) noexcept
{
	return editor ? reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->LayoutActivityState() : 0;
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT void __cdecl NotepadsEditorPauseLayoutWorkers(uint32_t pause) noexcept
{
	Scintilla::Internal::PauseBackgroundLayoutWorkers(pause != 0);
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT void __cdecl NotepadsEditorFailFullLayouts(uint32_t count) noexcept
{
	Scintilla::Internal::FailFullBackgroundLayouts(count);
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT void __cdecl NotepadsEditorFailLayoutAdoptions(
	uint64_t editor, uint32_t count) noexcept
{
	if (editor) reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->FailLayoutAdoptions(count);
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT void __cdecl NotepadsEditorFailBackgroundStages(
	uint64_t editor, uint32_t stages) noexcept
{
	if (editor) reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->FailBackgroundStages(stages);
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint32_t __cdecl NotepadsEditorCompleteBetweenPaintPhases(
	uint64_t editor, int64_t line) noexcept
{
	try {
		return editor ? reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->CompleteBetweenPaintPhases(line) : 0;
	} catch (...) { return 0x80000000U; }
}
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT uint32_t __cdecl NotepadsEditorRunLayoutTick(uint64_t editor) noexcept
{
	try {
		if (!editor) return 1;
		reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->RunLayoutTickForTest();
		return 0;
	} catch (...) { return 1; }
}
#undef NOTEPADS_EDITOR_TRACE_EXPORT
#endif

namespace Scintilla::Internal {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	uint32_t ScintillaWinUI::PendingLeadingLayouts() const noexcept {
		uint32_t pending = view.llc.HasDiscardedLeadingLayouts() ? 1U : 0U;
		for (const auto &entry : view.llc.VisibleLayouts())
			if (entry.second && entry.second->leadingLayout) ++pending;
		return pending;
	}
	bool ScintillaWinUI::CompareBackgroundGeometry(int64_t line) {
		if (line < 0 || line >= pdoc->LinesTotal()) return false;
		RefreshStyleData();
		auto current = view.RetrieveLineLayout(line, *this);
		if (!current || current->leadingLayout || current->validity != LineLayout::ValidLevel::lines) return false;
		if (current->PositionsCapacity() < static_cast<size_t>(current->maxLineLength) + 2) return false;
		AutoSurface surface(this);
		LineLayout reference(line, static_cast<int>(pdoc->LineStart(line + 1) - pdoc->LineStart(line)));
		view.LayoutLine(*this, surface, vs, &reference, wrapWidth);
		if (current->numCharsInLine != reference.numCharsInLine) return false;
		for (int byte = 0; byte <= reference.numCharsInLine; ++byte)
			if (current->GetPosition(byte) != reference.GetPosition(byte)) return false;
		return true;
	}
	uint32_t ScintillaWinUI::ReferenceLineWidth(int64_t line) {
		if (line < 0 || line >= pdoc->LinesTotal()) winrt::throw_hresult(E_INVALIDARG);
		RefreshStyleData();
		AutoSurface surface(this);
		if (!surface) winrt::throw_hresult(E_FAIL);
		struct RestoreWidth {
			EditView &view;
			int width;
			~RestoreWidth() { view.lineWidthMaxSeen = width; }
		} restore{view, view.lineWidthMaxSeen};
		// A fresh layout exercises the exact synchronous path rather than
		// querying whole-line DirectWrite caret-hit-test coordinates.
		LineLayout reference(line, static_cast<int>(pdoc->LineStart(line + 1) - pdoc->LineStart(line)));
		view.LayoutLine(*this, surface, vs, &reference, wrapWidth);
		const auto width = reference.paragraph ? reference.paragraph->WidthIncludingPadding() :
			reference.GetPosition(reference.numCharsInLine);
		return static_cast<uint32_t>(std::ceil(std::clamp(width, 0.0, static_cast<double>(INT_MAX))));
	}
	uint32_t ScintillaWinUI::LeadingPaintState(int64_t line) const noexcept {
		const auto &layouts = view.llc.VisibleLayouts();
		const auto found = layouts.find(line);
		if (found == layouts.end() || !found->second) return 0;
		const auto &pending = found->second->leadingLayout;
		return pending ? 1U | (pending->preview ? 2U : 0U) | (pending->lastPaintDeferred ? 4U : 0U) : 0U;
	}
	uint64_t ScintillaWinUI::LastCorrectLinePaint(int64_t line) const noexcept {
		const auto &layouts = view.llc.VisibleLayouts();
		const auto found = layouts.find(line);
		return found != layouts.end() && found->second ? found->second->diagnosticCorrectPaintQpc : 0;
	}
	uint64_t ScintillaWinUI::SnapshotCopyProgress(int64_t line) const noexcept {
		const auto &layouts = view.llc.VisibleLayouts();
		const auto found = layouts.find(line);
		if (found == layouts.end() || !found->second || !found->second->leadingLayout) return 0;
		const auto &pending = *found->second->leadingLayout;
		return (static_cast<uint64_t>(pending.sourceLength) << 32) | pending.copied;
	}
	void ScintillaWinUI::SnapshotCopyChunkLimit(uint32_t limit) noexcept {
		view.snapshotCopyChunkLimit = limit;
	}
	void ScintillaWinUI::FailLayoutAdoptions(uint32_t count) noexcept {
		view.failLayoutAdoptions = count;
	}
	void ScintillaWinUI::FailBackgroundStages(uint32_t stages) noexcept {
		view.failBackgroundStages = stages;
	}
	uint32_t ScintillaWinUI::CompleteBetweenPaintPhases(int64_t line) {
		if (line == -2) {
			view.beforeTextPhaseForTest = {};
			view.phaseCompletionLine = -1;
		} else if (line >= 0) {
			view.phaseCompletionLine = line;
			view.phaseCompletionState = 0;
			view.beforeTextPhaseForTest = [this, line] {
				const auto found = view.llc.VisibleLayouts().find(line);
				if (found == view.llc.VisibleLayouts().end() || !found->second || !found->second->leadingLayout) return;
				const auto &pending = *found->second->leadingLayout;
				if (pending.lastPaintDeferred) view.phaseCompletionState |= 1U;
				PauseBackgroundLayoutWorkers(false);
				const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
				while (pending.job && !pending.job->Ready() && !pending.job->Failed() && !pending.job->Ineligible() &&
					std::chrono::steady_clock::now() < deadline)
					::Sleep(1); // Diagnostic-only deterministic worker/UI interleaving.
				if (pending.job && pending.job->Ready()) view.phaseCompletionState |= 2U;
			};
		}
		return view.phaseCompletionState;
	}
	uint64_t ScintillaWinUI::FullLayoutStarted(int64_t line) const noexcept {
		const auto &layouts = view.llc.VisibleLayouts();
		const auto found = layouts.find(line);
		if (found == layouts.end() || !found->second || !found->second->leadingLayout) return 0;
		const auto &job = found->second->leadingLayout->job;
		return job && !job->Ready() && !job->Failed() && !job->Ineligible() ? job->FullStartedQpc() : 0;
	}
	uint64_t ScintillaWinUI::LayoutActivityState() const noexcept {
		return (view.backgroundLayoutGeneration << 32) | (view.RetainsVisibleLayouts() ? 1U : 0U) | (_idleSuspended ? 2U : 0U) | (_idleFinalized ? 4U : 0U) |
			(pendingWidthMeasure == WidthMeasure::metrics ? 8U : 0U) | (pendingWidthMeasure == WidthMeasure::content ? 16U : 0U) |
			(view.repaintLeadingLayouts ? 32U : 0U) | (_displayViewport ? 64U : 0U) | (_viewportRestore ? 128U : 0U) |
			(view.llc.HasDiscardedLeadingLayouts() ? 256U : 0U) | (_layoutTimer.IsEnabled() ? 512U : 0U);
	}
	void ScintillaWinUI::BenchmarkLeadingLayout(int64_t line, unsigned int threads, bool reuseTypography, uint64_t *results) {
		if (line < 0 || line >= pdoc->LinesTotal()) winrt::throw_hresult(E_INVALIDARG);
		RefreshStyleData();
		const auto start = pdoc->LineStart(line);
		const auto length = pdoc->LineEnd(line) - start;
		std::string text(static_cast<size_t>(length), '\0');
		pdoc->GetCharRange(text.data(), start, length);
		std::vector<std::string> segments;
		for (int repeat = 0; repeat < 3; ++repeat) {
			for (size_t offset = 0; offset < text.size();) {
				const auto remaining = std::string_view(text).substr(offset);
				const auto count = remaining.size() <= BreakFinder::lengthEachSubdivision ? remaining.size() :
					pdoc->SafeSegment(remaining.substr(0, BreakFinder::lengthEachSubdivision));
				segments.emplace_back(remaining.substr(0, count));
				offset += count;
			}
		}
		BenchmarkTextWidths(vs.styles[pdoc->StyleIndexAt(start)].font.get(), segments, threads, reuseTypography, results);
	}
#endif
	void ScintillaWinUI::SetDisplayLineMap(std::vector<DisplayGap> gaps, std::vector<TintedLineRange> tints) {
		if (!pdoc->IsReadOnly() || Wrapping() || pcs->HiddenLines())
			throw winrt::hresult_invalid_argument();
		auto base = ContractionStateCreate(pdoc->IsLarge());
		base->InsertLines(0, pdoc->LinesTotal() - 1);
		auto prepared = DisplayLineMapCreate(std::move(base), std::move(gaps), std::move(tints));
		pcs = std::move(prepared);
		SetTopLine(0, 0);
		SetScrollBars();
		Redraw();
	}
	void ScintillaWinUI::SetDisplayColours(unsigned int line, unsigned int gap, unsigned int hatch) {
		pcs->SetDisplayColours(line, gap, hatch);
		Redraw();
	}
	void ScintillaWinUI::SetDisplayHighlight(int64_t row, int64_t count, unsigned int colour) {
		if (row < 0 || count < 0 || row > pcs->LinesDisplayed() || count > pcs->LinesDisplayed() - row)
			throw winrt::hresult_invalid_argument();
		pcs->SetDisplayHighlight({static_cast<Sci::Line>(row), static_cast<Sci::Line>(count), colour});
		Redraw();
	}
}
#include "NativeJournal.h"
#include "Helpers.h"

//#define EnableTsfDebugMessages

#ifdef EnableTsfDebugMessages
static void WINAPIV DebugOut(const wchar_t *fmt, ...) {
	wchar_t s[2000];
	va_list args;
	va_start(args, fmt);
	vswprintf(s, 2000, fmt, args);
	va_end(args);
	OutputDebugStringW(s);
}
#endif

namespace {

/** Map the key codes to their equivalent Keys:: form. */
Scintilla::Keys KeyTranslate(uptr_t keyIn) noexcept {
	switch (keyIn) {
		case VK_DOWN:		return Scintilla::Keys::Down;
		case VK_UP:			return Scintilla::Keys::Up;
		case VK_LEFT:		return Scintilla::Keys::Left;
		case VK_RIGHT:		return Scintilla::Keys::Right;
		case VK_HOME:		return Scintilla::Keys::Home;
		case VK_END:		return Scintilla::Keys::End;
		case VK_PRIOR:		return Scintilla::Keys::Prior;
		case VK_NEXT:		return Scintilla::Keys::Next;
		case VK_DELETE:		return Scintilla::Keys::Delete;
		case VK_INSERT:		return Scintilla::Keys::Insert;
		case VK_ESCAPE:		return Scintilla::Keys::Escape;
		case VK_BACK:		return Scintilla::Keys::Back;
		case VK_TAB:		return Scintilla::Keys::Tab;
		case VK_RETURN:		return Scintilla::Keys::Return;
		case VK_ADD:		return Scintilla::Keys::Add;
		case VK_SUBTRACT:	return Scintilla::Keys::Subtract;
		case VK_DIVIDE:		return Scintilla::Keys::Divide;
		case VK_LWIN:		return Scintilla::Keys::Win;
		case VK_RWIN:		return Scintilla::Keys::RWin;
		case VK_APPS:		return Scintilla::Keys::Menu;
		case VK_OEM_2:		return static_cast<Scintilla::Keys>('/');
		case VK_OEM_3:		return static_cast<Scintilla::Keys>('`');
		case VK_OEM_4:		return static_cast<Scintilla::Keys>('[');
		case VK_OEM_5:		return static_cast<Scintilla::Keys>('\\');
		case VK_OEM_6:		return static_cast<Scintilla::Keys>(']');
		default:			return static_cast<Scintilla::Keys>(keyIn);
	}
}

// Simplify calling WideCharToMultiByte and MultiByteToWideChar by providing default parameters and using string view.

int MultiByteFromWideChar(UINT codePage, std::wstring_view wsv, LPSTR lpMultiByteStr, ptrdiff_t cbMultiByte) noexcept {
	return ::WideCharToMultiByte(codePage, 0, wsv.data(), static_cast<int>(wsv.length()), lpMultiByteStr, static_cast<int>(cbMultiByte), nullptr, nullptr);
}

int MultiByteLenFromWideChar(UINT codePage, std::wstring_view wsv) noexcept {
	return MultiByteFromWideChar(codePage, wsv, nullptr, 0);
}

int WideCharFromMultiByte(UINT codePage, std::string_view sv, LPWSTR lpWideCharStr, ptrdiff_t cchWideChar) noexcept {
	return ::MultiByteToWideChar(codePage, 0, sv.data(), static_cast<int>(sv.length()), lpWideCharStr, static_cast<int>(cchWideChar));
}

int WideCharLenFromMultiByte(UINT codePage, std::string_view sv) noexcept {
	return WideCharFromMultiByte(codePage, sv, nullptr, 0);
}

std::string StringEncode(std::wstring_view wsv, int codePage) {
	const int cchMulti = wsv.empty() ? 0 : MultiByteLenFromWideChar(codePage, wsv);
	std::string sMulti(cchMulti, 0);
	if (cchMulti) {
		MultiByteFromWideChar(codePage, wsv, sMulti.data(), cchMulti);
	}
	return sMulti;
}

std::wstring StringDecode(std::string_view sv, int codePage) {
	const int cchWide = sv.empty() ? 0 : WideCharLenFromMultiByte(codePage, sv);
	std::wstring sWide(cchWide, 0);
	if (cchWide) {
		WideCharFromMultiByte(codePage, sv, sWide.data(), cchWide);
	}
	return sWide;
}

std::wstring StringMapCase(std::wstring_view wsv, DWORD mapFlags) {
	const int charsConverted = ::LCMapStringEx(LOCALE_NAME_SYSTEM_DEFAULT, mapFlags,
		wsv.data(), static_cast<int>(wsv.length()), nullptr, 0, nullptr, nullptr, 0);
	std::wstring wsConverted(charsConverted, 0);
	if (charsConverted) {
		::LCMapStringEx(LOCALE_NAME_SYSTEM_DEFAULT, mapFlags,
			wsv.data(), static_cast<int>(wsv.length()), wsConverted.data(), charsConverted, nullptr, nullptr, 0);
	}
	return wsConverted;
}

}

namespace Scintilla::Internal {

	using winrt::WinUIEditor::EditorSyntaxPauseReason;

	// Removing 'magic' numbers here would not help here.

	// NOLINTBEGIN(*-magic-numbers)

	UINT CodePageFromCharSet(CharacterSet characterSet, UINT documentCodePage) noexcept {
		if (documentCodePage == CpUtf8) {
			return CpUtf8;
		}
		switch (characterSet) {
		case CharacterSet::Ansi: return codePageWindowsLatin;
		case CharacterSet::Default: return documentCodePage ? documentCodePage : codePageWindowsLatin;
		case CharacterSet::Baltic: return 1257;
		case CharacterSet::ChineseBig5: return 950;
		case CharacterSet::EastEurope: return 1250;
		case CharacterSet::GB2312: return 936;
		case CharacterSet::Greek: return 1253;
		case CharacterSet::Hangul: return 949;
		case CharacterSet::Mac: return 10000;
		case CharacterSet::Oem: return 437;
		case CharacterSet::Russian: return 1251;
		case CharacterSet::ShiftJis: return 932;
		case CharacterSet::Turkish: return 1254;
		case CharacterSet::Johab: return 1361;
		case CharacterSet::Hebrew: return 1255;
		case CharacterSet::Arabic: return 1256;
		case CharacterSet::Vietnamese: return 1258;
		case CharacterSet::Thai: return 874;
		case CharacterSet::Iso8859_15: return 28605;
		// Not supported
		case CharacterSet::Cyrillic: return documentCodePage;
		case CharacterSet::Symbol: return documentCodePage;
		default: break;
		}
		return documentCodePage;
	}

	// NOLINTEND(*-magic-numbers)

	constexpr uint8_t NotifyMessageId = 1;
	class NotifyMessage
		: public IMessage
	{
	private:
		uptr_t _wParam;
		NotificationData _notificationData;
		bool _notifyTsf;
		Sci::Position _deletedUtf16Length;
		std::string _text;

	public:
		NotifyMessage(uptr_t wParam, NotificationData notificationData, bool notifyTsf, Sci::Position deletedUtf16Length)
		{
			_wParam = wParam;
			_notificationData = notificationData;
			_notifyTsf = notifyTsf;
			_deletedUtf16Length = deletedUtf16Length;
			if (_notificationData.text)
			{
				_text = { _notificationData.text, static_cast<size_t>(_notificationData.length) };
				_notificationData.text = _text.c_str();
			}
		}

		uint8_t Type() const override
		{
			return NotifyMessageId;
		}

		uptr_t WParam() const
		{
			return _wParam;
		}

		bool NotifyTsf() const
		{
			return _notifyTsf;
		}

		Sci::Position DeletedUtf16Length() const { return _deletedUtf16Length; }

		NotificationData const &NotificationData() const
		{
			return _notificationData;
		}
	};

	constexpr uint8_t KeyMessageId = 2;
	class KeyMessage
		: public IMessage
	{
	public:
		enum class KeyEventType
		{
			KeyDown,
		};

	private:
		KeyEventType _keyEvent;
		winrt::Windows::System::VirtualKey _key;
		winrt::Windows::System::VirtualKeyModifiers _modifiers;
		bool _isExtendedKey;

	public:
		KeyMessage(KeyEventType keyEvent, winrt::Windows::System::VirtualKey key, winrt::Windows::System::VirtualKeyModifiers modifiers, bool const isExtendedKey)
		{
			_keyEvent = keyEvent;
			_key = key;
			_modifiers = modifiers;
			_isExtendedKey = isExtendedKey;
		}

		uint8_t Type() const override
		{
			return KeyMessageId;
		}

		KeyEventType KeyEvent() const
		{
			return _keyEvent;
		}

		winrt::Windows::System::VirtualKey Key() const
		{
			return _key;
		}

		winrt::Windows::System::VirtualKeyModifiers Modifiers() const
		{
			return _modifiers;
		}

		bool IsExtendedKey()
		{
			return _isExtendedKey;
		}
	};

	constexpr uint8_t PointerMessageId = 3;
	class PointerMessage
		: public IMessage
	{
	public:
		enum class PointerEventType
		{
			PointerPressed,
			RightPointerPressed,
			PointerMoved,
			PointerReleased,
		};

	private:
		PointerEventType _pointerEvent;
		winrt::Windows::Foundation::Point _point;
		uint64_t _timestamp;
		winrt::Windows::System::VirtualKeyModifiers _modifiers;
		winrt::DUI::PointerPoint _pointerPoint{ nullptr };

	public:
		PointerMessage(PointerEventType pointerEvent, winrt::Windows::Foundation::Point point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers, winrt::DUI::PointerPoint const &pointerPoint = nullptr)
		{
			_pointerEvent = pointerEvent;
			_point = point;
			_timestamp = timestamp;
			_modifiers = modifiers;
			_pointerPoint = pointerPoint;
		}

		uint8_t Type() const override
		{
			return PointerMessageId;
		}

		PointerEventType PointerEvent() const
		{
			return _pointerEvent;
		}

		winrt::Windows::Foundation::Point const &Point()
		{
			return _point;
		}

		uint64_t Timestamp()
		{
			return _timestamp;
		}

		winrt::Windows::System::VirtualKeyModifiers Modifiers()
		{
			return _modifiers;
		}

		winrt::DUI::PointerPoint PointerPoint()
		{
			return _pointerPoint;
		}
	};

	constexpr uint8_t CharacterReceivedMessageId = 4;
	class CharacterReceivedMessage
		: public IMessage
	{
	private:
		char16_t _character;

	public:
		CharacterReceivedMessage(char16_t character)
		{
			_character = character;
		}

		uint8_t Type() const override
		{
			return CharacterReceivedMessageId;
		}

		char16_t Character() const
		{
			return _character;
		}
	};

	static constexpr auto MarkerSymbolChevronDown{ 1989 };
	static constexpr auto MarkerSymbolChevronRight{ 1990 };

	static void DrawChevronFolder(Surface *surface, const PRectangle &rcWhole, const Font *fontForCharacter, int tFold, Scintilla::MarginType marginStyle, const void *lineMarker)
	{
		const auto ln{ const_cast<LineMarker *>(reinterpret_cast<LineMarker const *>(lineMarker)) };
		const auto open{ ln->markType == static_cast<MarkerSymbol>(MarkerSymbolChevronDown) };
		if (!open && ln->markType != static_cast<MarkerSymbol>(MarkerSymbolChevronRight))
		{
			ln->customDraw = nullptr;
			ln->Draw(surface, rcWhole, fontForCharacter, static_cast<LineMarker::FoldPart>(tFold), marginStyle);
			ln->customDraw = &DrawChevronFolder;
			return;
		}

		const XYPOSITION height{ (rcWhole.right - rcWhole.left) * 1.1 };
		const auto font{ GetChevronFontFromSurface(*surface, height) };

		// Scintilla's UTF-8 drawing interface takes byte strings.
		const std::string_view text{ open ? "\xEE\xA5\xB2" : "\xEE\xA5\xB4" }; // U+E972 / U+E974
		const XYPOSITION width = surface->WidthTextUTF8(font.get(), text);
		const PRectangle rc(rcWhole.left, rcWhole.top, rcWhole.right, rcWhole.bottom);
		PRectangle rcText = rc;
		rcText.left += (rc.Width() - width) / 2;
		rcText.right = rcText.left + width;
		rcText.top += (rc.Height() - height) / 2;
		rcText.bottom = rcText.top + height;
		surface->DrawTextTransparentUTF8(rcText, font.get(), rcText.bottom,
			text, ln->back);
	}

	ScintillaWinUI::ScintillaWinUI(std::shared_ptr<WinUIEditor::MainWrapper> const &wrapper)
	{
		_mainWrapper = wrapper;
		wMain = static_cast<WinUIEditor::Wrapper *>(_mainWrapper.get());

		ct.verticalOffset = 0;
		ct.colourLight = ColourRGBA(0, 0, 0, 0);
		ct.colourShade = ColourRGBA(0, 0, 0, 0);

		// This is a legacy Scintilla feature that is recommended to be disabled (though not deprecated)
		// It is not currently supported in EditorBaseControl because it is a performance hit and is redundant
		commandEvents = false;

		view.bufferedDraw = false;
		view.enableBackgroundLayout = true;

		// Hack to add a custom arrow type for folding (1989 chevron down, 1990 chevron right) to avoid modifying margin drawing source
		// Todo: Place behind option
		vs.markers[static_cast<int>(Scintilla::MarkerOutline::Folder)].customDraw = &DrawChevronFolder;
		vs.markers[static_cast<int>(Scintilla::MarkerOutline::FolderEnd)].customDraw = &DrawChevronFolder;
		vs.markers[static_cast<int>(Scintilla::MarkerOutline::FolderOpen)].customDraw = &DrawChevronFolder;
		vs.markers[static_cast<int>(Scintilla::MarkerOutline::FolderOpenMid)].customDraw = &DrawChevronFolder;

		pdoc->AllocateLineCharacterIndex(Scintilla::LineCharacterIndexType::Utf16);

		// CoreWindow supplies ordered keyboard text through CoreText. Creating a
		// desktop thread manager can succeed in UWP too, but its deferred text
		// delivery lets a following navigation/edit key discard pending input.
		// Keep the ACP/CharacterReceived path for classic XAML Islands hosts.
		MULTI_QI mq = { &__uuidof(ITfThreadMgr2), nullptr, 0 };
		_tsfCore = !WinUIEditor::IsClassicWindow() || FAILED(CoCreateInstanceFromApp(CLSID_TF_ThreadMgr, nullptr, CLSCTX_INPROC_SERVER, nullptr, 1, &mq));
		if (_tsfCore)
		{
			auto manager{ winrt::Windows::UI::Text::Core::CoreTextServicesManager::GetForCurrentView() };
			_inputLanguageChangedRevoker = manager.InputLanguageChanged(winrt::auto_revoke, { this, &ScintillaWinUI::OnInputLanguageChanged });
			_editContext = manager.CreateEditContext();
			_editContext.InputScope(winrt::Windows::UI::Text::Core::CoreTextInputScope::Text); // Todo: make sure this is needed. Update: Unset value is 0, Default
			_textRequestedRevoker = _editContext.TextRequested(winrt::auto_revoke, { this, &ScintillaWinUI::OnTextRequested });
			_selectionRequestedRevoker = _editContext.SelectionRequested(winrt::auto_revoke, { this, &ScintillaWinUI::OnSelectionRequested });
			_focusRemovedRevoker = _editContext.FocusRemoved(winrt::auto_revoke, { this, &ScintillaWinUI::OnFocusRemoved });
			_textUpdatingRevoker = _editContext.TextUpdating(winrt::auto_revoke, { this, &ScintillaWinUI::OnTextUpdating });
			_selectionUpdatingRevoker = _editContext.SelectionUpdating(winrt::auto_revoke, { this, &ScintillaWinUI::OnSelectionUpdating });
			_formatUpdatingRevoker = _editContext.FormatUpdating(winrt::auto_revoke, { this, &ScintillaWinUI::OnFormatUpdating });
			_layoutRequestedRevoker = _editContext.LayoutRequested(winrt::auto_revoke, { this, &ScintillaWinUI::OnLayoutRequested });
			_compositionStartedRevoker = _editContext.CompositionStarted(winrt::auto_revoke, { this, &ScintillaWinUI::OnCompositionStarted });
			_compositionCompletedRevoker = _editContext.CompositionCompleted(winrt::auto_revoke, { this, &ScintillaWinUI::OnCompositionCompleted });
			// Todo: needs to close touch keyboard on backspace etc.
		}
		else
		{
			winrt::check_hresult(mq.hr);
			winrt::copy_from_abi(_tfThreadManager, mq.pItf);
			winrt::check_hresult(_tfThreadManager->Activate(&_tfClientId));
			winrt::check_hresult(_tfThreadManager->CreateDocumentMgr(_tfDocumentManager.put()));
			winrt::check_hresult(_tfDocumentManager->CreateContext(_tfClientId, 0, static_cast<ITextStoreACP2 *>(this), _tfContext.put(), &_tfEditCookie));
			winrt::check_hresult(_tfDocumentManager->Push(_tfContext.get()));
			// Todo: This is cleaned up in the Finalize method. Make sure everything is truly shut down
		}

		_caretTickRevoker = _caretTimer.Tick(winrt::auto_revoke, { this, &ScintillaWinUI::OnCaretTimerTick });
		_scrollTickRevoker = _scrollTimer.Tick(winrt::auto_revoke, { this, &ScintillaWinUI::OnScrollTimerTick });
		_widenTickRevoker = _widenTimer.Tick(winrt::auto_revoke, { this, &ScintillaWinUI::OnWidenTimerTick });
		_dwellTickRevoker = _dwellTimer.Tick(winrt::auto_revoke, { this, &ScintillaWinUI::OnDwellTimerTick });
		_idleTimer.Interval(std::chrono::milliseconds(16));
		_idleTickRevoker = _idleTimer.Tick(winrt::auto_revoke, { this, &ScintillaWinUI::OnIdleTimerTick });
		_layoutTimer.Interval(std::chrono::milliseconds(16));
		_layoutTickRevoker = _layoutTimer.Tick(winrt::auto_revoke, { this, &ScintillaWinUI::OnLayoutTimerTick });

		technology = Scintilla::Technology::DirectWrite; // Todo: This should be the default anyway
		if (!LoadD2D())
		{
			winrt::throw_hresult(E_UNEXPECTED); // Todo: Better exception
		}
	}

	Scintilla::KeyMod ScintillaWinUI::WindowsModifiers(winrt::Windows::System::VirtualKeyModifiers modifiers)
	{
		return ModifierFlags(
			static_cast<int>(modifiers) & static_cast<int>(winrt::Windows::System::VirtualKeyModifiers::Shift),
			static_cast<int>(modifiers) & static_cast<int>(winrt::Windows::System::VirtualKeyModifiers::Control),
			static_cast<int>(modifiers) & static_cast<int>(winrt::Windows::System::VirtualKeyModifiers::Menu), // Menu is alt key
			false, // No meta key
			static_cast<int>(modifiers) & static_cast<int>(winrt::Windows::System::VirtualKeyModifiers::Windows)); // Super key is actually Windows logo key
	}

	void ScintillaWinUI::AddWString(std::wstring_view wsv, CharacterSource charSource) {
		if (wsv.empty())
		{
			return;
		}

		const int codePage = CodePageOfDocument();
		for (size_t i = 0; i < wsv.size(); ) {
			const size_t ucWidth = UTF16CharLength(wsv[i]);
			const std::string docChar = StringEncode(wsv.substr(i, ucWidth), codePage);

			InsertCharacter(docChar, charSource);
			i += ucWidth;
		}
	}

	std::string ScintillaWinUI::EncodeWString(std::wstring_view wsv) {
		return StringEncode(wsv, CodePageOfDocument());
	}

	void ScintillaWinUI::ProcessCharacterReceivedMessage(char16_t character)
	{
		// Todo: Make sure this updates TSF caret position correctly

		// Win32 code is:
		// ((wParam >= 128) || !iscntrl(static_cast<int>(wParam))) || !lastKeyDownConsumed
		// We are blocking control characters because, unlike in Win32, keyboard accelerators
		// do not override them
		if (character >= 128 || (!lastKeyDownConsumed && !iscntrl(static_cast<int>(character)))) {
			wchar_t wcs[3] = { static_cast<wchar_t>(character), 0 };
			unsigned int wclen = 1;
			if (IS_HIGH_SURROGATE(wcs[0])) { // There is a WinRT API UnicodeCharacters.IsHighSurrogate for this, but it is probably lower performance for no gain
				// If this is a high surrogate character, we need a second one
				lastHighSurrogateChar = wcs[0];
				return;
			}
			else if (IS_LOW_SURROGATE(wcs[0])) {
				wcs[1] = wcs[0];
				wcs[0] = lastHighSurrogateChar;
				lastHighSurrogateChar = 0;
				wclen = 2;
			}

			if (_tsfCore || _tfTextStoreACPSink)
			{
				TS_TEXTCHANGE chg{};
				if (!TextStoreConversions::TryAcp(DocPositionToAcp(SelectionStart().Position()), chg.acpStart) ||
					!TextStoreConversions::TryAcp(DocPositionToAcp(SelectionEnd().Position()), chg.acpOldEnd) ||
					!TextStoreConversions::TryAcpAdd(chg.acpStart, wclen, chg.acpNewEnd)) return;
				_shouldNotifyTsf = false;
				AddWString(std::wstring_view(wcs, wclen), CharacterSource::DirectInput);
				_shouldNotifyTsf = true;
				if (_tsfCore)
				{
					_editContext.NotifyTextChanged(winrt::Windows::UI::Text::Core::CoreTextRange{ chg.acpStart, chg.acpOldEnd }, chg.acpNewEnd - chg.acpStart, winrt::Windows::UI::Text::Core::CoreTextRange{ chg.acpNewEnd, chg.acpNewEnd });
					//_editContext.NotifySelectionChanged(winrt::Windows::UI::Text::Core::CoreTextRange{ static_cast<int32_t>(DocPositionToAcp(SelectionStart().Position())), static_cast<int32_t>(DocPositionToAcp(SelectionEnd().Position())) });
				}
				else if (_tfTextStoreACPSink)
				{
					_tfTextStoreACPSink->OnTextChange(0, &chg);
					// Todo: Figure out if adding OnSelectionChange here was ever needed
					//_tfTextStoreACPSink->OnSelectionChange();
				}
			}
			else
			{
				AddWString(std::wstring_view(wcs, wclen), CharacterSource::DirectInput);
			}
		}
	}

	// Todo: wParam might not make sense here
	void ScintillaWinUI::NotifyModified(Document *document, DocModification modification, void *userData)
	{
		if (FlagSet(modification.modificationType, ModificationFlags::InsertText | ModificationFlags::DeleteText))
		{
			CancelSmoothScroll();
			++_documentRevision;
			if (_syntaxState)
			{
				const auto previous = _syntaxState->PauseReason();
				try
				{
					if (document->StyleStorageFailed()) _syntaxState->PauseForMemory();
					else if (document->InAtomicReplacement()) _syntaxState->Reset(*document);
					else _syntaxState->Changed(*document, modification);
				}
				catch (const std::bad_alloc &) { _syntaxState->PauseForMemory(); }
				// The host reinstalls syntax after a complete streamed publication.
				// Do not allocate optional storage inside its synthetic text events.
				if (!document->InAtomicReplacement() || _syntaxState->PauseReason() != EditorSyntaxPauseReason::None)
					document->SetStyleStorage(_syntaxState->PauseReason() == EditorSyntaxPauseReason::None);
				if (document->StyleStorageFailed()) _syntaxState->PauseForMemory();
				if (previous != _syntaxState->PauseReason())
				{
					if (_syntaxState->PauseReason() == EditorSyntaxPauseReason::Memory) PauseSyntaxForMemory();
					else ResetSyntaxStyles();
				}
			}
		}
		// With undo disabled, DeleteText has no retained text pointer. Capture
		// its UTF-16 length while the range still exists, independently of the
		// public modification mask (which may exclude BeforeDelete). Atomic
		// replacement always passes the previous text, so skip the O(n) count.
		if (FlagSet(modification.modificationType, ModificationFlags::BeforeDelete) && !document->InAtomicReplacement())
		{
			_deletedUtf16Length = document->CountUTF16(modification.position,
				modification.position + modification.length);
		}
		__super::NotifyModified(document, modification, userData);
	}

	void ScintillaWinUI::ProcessNotifyMessage(uptr_t /*wParam*/, NotificationData const &notificationData, bool notifyTsf, Sci::Position deletedUtf16Length)
	{
		if (_idleFinalized) return;
		if (notificationData.nmhdr.code == Scintilla::Notification::UpdateUI && FlagSet(notificationData.updated, Update::Selection))
			ClaimSelection();

		const bool modified = notificationData.nmhdr.code == Notification::Modified;
		const bool textChanged = modified && FlagSet(notificationData.modificationType,
			ModificationFlags::InsertText | ModificationFlags::DeleteText);
		TS_TEXTCHANGE change{};
		int utf16Length = 0;
		LONG selectionStart = 0;
		LONG selectionEnd = 0;
		if (notifyTsf && (_tsfCore || _tfTextStoreACPSink) && textChanged)
		{
			// Capture coordinates and counted text while native storage is valid.
			// Public callbacks can change selections and other editor state.
			change.acpStart = static_cast<LONG>(DocPositionToAcp(notificationData.position));
			utf16Length = notificationData.text
				? WideCharLenFromMultiByte(IsUnicodeMode() ? CP_UTF8 : pdoc->dbcsCodePage,
					std::string_view{ notificationData.text, static_cast<size_t>(notificationData.length) })
				: static_cast<int>(deletedUtf16Length);
			const bool inserted = FlagSet(notificationData.modificationType, ModificationFlags::InsertText);
			change.acpOldEnd = change.acpStart + (inserted ? 0 : utf16Length);
			change.acpNewEnd = change.acpStart + (inserted ? utf16Length : 0);
			// Typing has not yet moved the caret past inserted text, so report
			// the insertion end. A deletion delivered now has already moved the
			// selection, so report it: a host edit away from the caret must not
			// tell TSF that the caret moved to the edit. A queued deletion's
			// selection is stale by the time it is delivered.
			selectionStart = selectionEnd = change.acpNewEnd;
			if (_tsfCore && !inserted && _lock == NONE)
			{
				// Backspace and Delete leave the caret at the deletion, which is
				// already counted; recounting a long line costs time per key.
				const auto start{ SelectionStart().Position() };
				const auto end{ SelectionEnd().Position() };
				if (start != notificationData.position) selectionStart = static_cast<LONG>(DocPositionToAcp(start));
				selectionEnd = end == start ? selectionStart : static_cast<LONG>(DocPositionToAcp(end));
			}
		}

		SendMessage(WM_NOTIFY, GetCtrlID(), reinterpret_cast<LPARAM>(&notificationData));

		if (!notifyTsf || !(_tsfCore || _tfTextStoreACPSink)) return;
		if (textChanged)
		{
			if (_tsfCore)
				_editContext.NotifyTextChanged({ change.acpStart, change.acpOldEnd },
					change.acpNewEnd - change.acpStart, { selectionStart, selectionEnd });
			else if (_tfTextStoreACPSink)
			{
#ifdef EnableTsfDebugMessages
				DebugOut(L"OnTextChange, Start: %d, Old End: %d, New End: %d\n", change.acpStart, change.acpOldEnd, change.acpNewEnd);
#endif
				_tfTextStoreACPSink->OnTextChange(0, &change);
			}
		}
		else if (notificationData.nmhdr.code == Notification::UpdateUI)
		{
			if (_tsfCore) _editContext.NotifyLayoutChanged();
			else if (_tfTextStoreACPSink) _tfTextStoreACPSink->OnLayoutChange(TS_LC_CHANGE, 0);
		}
	}

	void ScintillaWinUI::ProcessMessage(std::unique_ptr<IMessage> const &message)
	{
		switch (message->Type())
		{
		case NotifyMessageId:
		{
			const auto notifyMessage{ static_cast<NotifyMessage *>(message.get()) };
			ProcessNotifyMessage(notifyMessage->WParam(), notifyMessage->NotificationData(), notifyMessage->NotifyTsf(), notifyMessage->DeletedUtf16Length());
		}
		break;

		case KeyMessageId:
		{
			const auto keyMessage{ static_cast<KeyMessage *>(message.get()) };
			switch (keyMessage->KeyEvent())
			{
			case KeyMessage::KeyEventType::KeyDown:
				ProcessKeyDownMessage(keyMessage->Key(), keyMessage->Modifiers(), keyMessage->IsExtendedKey(), nullptr);
				break;
			}
		}
		break;

		case PointerMessageId:
		{
			const auto pointerMessage{ static_cast<PointerMessage *>(message.get()) };
			switch (pointerMessage->PointerEvent())
			{
			case PointerMessage::PointerEventType::PointerPressed:
				ProcessPointerPressedMessage(pointerMessage->Point(), pointerMessage->Timestamp(), pointerMessage->Modifiers());
				break;
			case PointerMessage::PointerEventType::RightPointerPressed:
				ProcessRightPointerPressedMessage(pointerMessage->Point(), pointerMessage->Timestamp(), pointerMessage->Modifiers());
				break;
			case PointerMessage::PointerEventType::PointerMoved:
				ProcessPointerMovedMessage(pointerMessage->Point(), pointerMessage->Timestamp(), pointerMessage->Modifiers(), pointerMessage->PointerPoint());
				break;
			case PointerMessage::PointerEventType::PointerReleased:
				ProcessPointerReleasedMessage(pointerMessage->Point(), pointerMessage->Timestamp(), pointerMessage->Modifiers());
				break;
			}
		}
		break;

		case CharacterReceivedMessageId:
		{
			const auto characterReceivedMessage{ static_cast<CharacterReceivedMessage *>(message.get()) };
			ProcessCharacterReceivedMessage(characterReceivedMessage->Character());
		}
		break;
		}
	}

	constexpr bool KeyboardIsNumericKeypadFunction(winrt::Windows::System::VirtualKey key, bool const isExtendedKey)
	{
		if (isExtendedKey)
		{
			// Not from the numeric keypad
			return false;
		}

		switch (key)
		{
		case winrt::Windows::System::VirtualKey::Insert: // 0
		case winrt::Windows::System::VirtualKey::End: // 1
		case winrt::Windows::System::VirtualKey::Down: // 2
		case winrt::Windows::System::VirtualKey::PageDown: // 3
		case winrt::Windows::System::VirtualKey::Left: // 4
		case winrt::Windows::System::VirtualKey::Clear: // 5
		case winrt::Windows::System::VirtualKey::Right: // 6
		case winrt::Windows::System::VirtualKey::Home: // 7
		case winrt::Windows::System::VirtualKey::Up: // 8
		case winrt::Windows::System::VirtualKey::PageUp: // 9
			return true;
		default:
			return false;
		}
	}

	void ScintillaWinUI::ProcessKeyDownMessage(winrt::Windows::System::VirtualKey key, winrt::Windows::System::VirtualKeyModifiers modifiers, bool const isExtendedKey, bool *handled)
	{
		CancelSmoothScroll();
		lastKeyDownConsumed = false;
		if (handled
			&& (static_cast<int>(modifiers) & static_cast<int>(winrt::Windows::System::VirtualKeyModifiers::Menu))
			&& KeyboardIsNumericKeypadFunction(key, isExtendedKey))
		{
			// Don't interpret these as they may be characters entered by number.
			*handled = false;
			return;
		}
		const int ret = KeyDownWithModifiers(
			KeyTranslate(static_cast<uptr_t>(key)),
			WindowsModifiers(modifiers),
			&lastKeyDownConsumed);

		// On Win32, the newline is inserted by CharacterReceived. This works fine
		// On UWP, the tab key event works because TSF seems to automatically check for the cursor position after the key is pressed regardless of what we do
		// UPDATE: in order to prevent XAML from moving focus on tab, we mark the tab key as handled, which prevents TSF from getting it, so now we do the same for tab
		// It does not do this for delete or backspace, but I don't think it would need to
		// It does not do this for enter, so this is an ugly special case. Space is handled by SetText anyway
		// Todo: There might be some other whitespace keys that cause a similar problem!
		// Todo: Win32 gets \r, UWP gets \r\n
		if ((key == winrt::Windows::System::VirtualKey::Enter || key == winrt::Windows::System::VirtualKey::Tab)
			&& (modifiers == winrt::Windows::System::VirtualKeyModifiers::None || modifiers == winrt::Windows::System::VirtualKeyModifiers::Shift))
		{
			ClaimSelection(); // Todo: May be redundant due to call in ProcessNotifyMessage
		}

		if (handled && !ret && !lastKeyDownConsumed)
		{
			*handled = false;
		}
	}

	void ScintillaWinUI::ImeEndComposition()
	{
		// Called when IME Window closed
		// clear IME composition state.
		view.imeCaretBlockOverride = false;
		pdoc->TentativeUndo(); // Todo: IME undo support needs work
		ShowCaretAtCurrentPosition();
	}

	void ScintillaWinUI::CharacterReceived(char16_t character)
	{
		if (_lock != NONE)
		{
			msgq.push(std::make_unique<CharacterReceivedMessage>(character));
		}
		else
		{
			ProcessCharacterReceivedMessage(character);
		}
	}

	bool ScintillaWinUI::ShouldShowContextMenu(winrt::Windows::Foundation::Point const &point)
	{
		return ShouldDisplayPopup(Point{ point.X, point.Y });
	}

	void ScintillaWinUI::HandleCallTipClick(winrt::Windows::Foundation::Point const &point)
	{
		ct.MouseClick(Point{ point.X, point.Y });
		CallTipClick();
	}

	void ScintillaWinUI::HandleCallTipPointerMove(winrt::Windows::Foundation::Point const &point)
	{
		ct.MouseMove(Point{ point.X, point.Y });
	}

	void ScintillaWinUI::SetSyntaxLexer(winrt::hstring const &name, winrt::array_view<winrt::hstring const> keywords,
		winrt::array_view<winrt::hstring const> propertyNames, winrt::array_view<winrt::hstring const> propertyValues)
	{
		if (propertyNames.size() != propertyValues.size()) throw winrt::hresult_invalid_argument();
		if (name.empty())
		{
			if (auto lex = pdoc->GetLexInterface()) lex->SetInstance(nullptr);
			_syntaxState.reset();
			_syntaxMemoryPaused = false;
			pdoc->SetStyleStorage(false);
			ResetSyntaxStyles();
			return;
		}
		try
		{
#ifdef _DEBUG
			WinUIEditor::CheckSyntaxAllocationForTesting(WinUIEditor::SyntaxFaultPoint::SharedState);
#endif
			auto state = std::make_shared<WinUIEditor::SyntaxHighlightingState>();
			try { state->Reset(*pdoc); }
			catch (const std::bad_alloc &) { state->PauseForMemory(); }
			if (state->PauseReason() == EditorSyntaxPauseReason::Memory) { PauseSyntaxForMemory(); return; }
			auto lexer = WinUIEditor::CreateSyntaxLexer(to_string(name), state);
			for (uint32_t slot = 0; slot < keywords.size(); ++slot)
				lexer->WordListSet(static_cast<int>(slot), to_string(keywords[slot]).c_str());
			for (uint32_t property = 0; property < propertyNames.size(); ++property)
				lexer->PropertySet(to_string(propertyNames[property]).c_str(), to_string(propertyValues[property]).c_str());
#ifdef _DEBUG
			WinUIEditor::CheckSyntaxAllocationForTesting(WinUIEditor::SyntaxFaultPoint::LexInterface);
#endif
			// Prepare the lex interface before changing styles or lexer ownership.
			DocumentLexState();
			// Streaming candidates remain StylesNone; coloring is optional after publication.
			pdoc->SetStyleStorage(state->PauseReason() == EditorSyntaxPauseReason::None);
			if (pdoc->StyleStorageFailed()) { PauseSyntaxForMemory(); return; }
			pdoc->GetLexInterface()->SetInstance(lexer.release());
			_syntaxState = std::move(state);
			_syntaxMemoryPaused = false;
		}
		catch (const std::bad_alloc &) { PauseSyntaxForMemory(); return; }
		ResetSyntaxStyles();
	}

	void ScintillaWinUI::ResetSyntaxStyles()
	{
		// Without a lexer, idle styling never completes and keeps the idle timer running.
		idleStyling = _syntaxState ? IdleStyling::ToVisible : IdleStyling::None;
		// Only clear lexical styles; contraction state also owns word-wrap heights.
		pdoc->decorations->DeleteLexerDecorations();
		pdoc->StartStyling(0);
		pdoc->SetStyleFor(pdoc->Length(), 0);
		if (_syntaxState && _syntaxState->PauseReason() == EditorSyntaxPauseReason::None) pdoc->ModifiedAt(0);
		else needIdleStyling = false;
		// A syntax reset must publish an epoch even when all styles were already
		// zero or style storage is disabled, so SetStyleFor sent no ChangeStyle.
		// If it did send one, the extra epoch deliberately takes the cache's
		// full revalidation path rather than acknowledging a single range change.
		pdoc->IncrementStyleClock();
		view.llc.Invalidate(LineLayout::ValidLevel::invalid);
		Redraw();
	}

	winrt::WinUIEditor::EditorSyntaxPauseReason ScintillaWinUI::SyntaxHighlightingPauseReason() const noexcept
	{
		if (_syntaxMemoryPaused) return EditorSyntaxPauseReason::Memory;
		return _syntaxState ? _syntaxState->PauseReason() : EditorSyntaxPauseReason::None;
	}

	void ScintillaWinUI::PauseSyntaxForMemory()
	{
		// This state requires no allocation even if creating the shared state failed.
		_syntaxMemoryPaused = true;
		if (auto lex = pdoc->GetLexInterface()) lex->SetInstance(nullptr);
		_syntaxState.reset();
		pdoc->SetStyleStorage(false);
		ResetSyntaxStyles();
	}

	void ScintillaWinUI::NotifyStylingCompleted(Document *document, void *)
	{
		// Release a failed lexer only after its Lex/Fold and Colourise scopes exited.
		if (document == pdoc && _syntaxState && _syntaxState->PauseReason() == EditorSyntaxPauseReason::Memory) PauseSyntaxForMemory();
	}

	bool ScintillaWinUI::SetIdle(bool enabled)
	{
		// StopTimers has already stopped a suspended idle timer.
		if (_idleFinalized || _idleSuspended) return false;
		if (enabled)
		{
			if (!_idleTimer.IsEnabled()) _idleTimer.Start();
		}
		else _idleTimer.Stop();
		return true;
	}

	void ScintillaWinUI::QueueIdleWork(WorkItems items, Sci::Position upTo)
	{
		ScintillaBase::QueueIdleWork(items, upTo);
		SetIdle(true);
	}

	void ScintillaWinUI::IdleWork()
	{
		NOTEPADS_EDITOR_TRACE(workTrace, IdleWork);
		const auto items = workNeeded.items;
		workNeeded.Reset();
		if (FlagSet(items, WorkItems::style))
			StyleAreaBounded(GetClientDrawingRectangle(), false);
		NotifyUpdateUI();
	}

	void ScintillaWinUI::OnIdleTimerTick(winrt::Windows::Foundation::IInspectable const &, winrt::Windows::Foundation::IInspectable const &)
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		::Notepads::Editor::Diagnostics::UiTrace::Scope trace{::Notepads::Editor::Diagnostics::UiTrace::Phase::IdleTick};
#endif
		if (_idleSuspended || _idleFinalized) return;
		if (workNeeded.items != WorkItems::none) IdleWork();
		const auto more = [this] {
			NOTEPADS_EDITOR_TRACE(idleTrace, EditorIdle);
			return Idle();
		}();
		if (view.HasPendingLeadingLayouts()) QueueLeadingLayoutWork();
		if (!more && workNeeded.items == WorkItems::none) SetIdle(false);
	}

	void ScintillaWinUI::QueueLeadingLayoutWork()
	{
		if (_idleFinalized || _idleSuspended || !view.RetainsVisibleLayouts()) return;
		const auto interval = std::chrono::milliseconds(view.HasPendingLeadingPreviewWork() ? 4 : 16);
		if (_layoutTimer.Interval() != interval) _layoutTimer.Interval(interval);
		if (!_layoutTimer.IsEnabled()) _layoutTimer.Start();
	}

	void ScintillaWinUI::OnLayoutTimerTick(winrt::Windows::Foundation::IInspectable const &,
		winrt::Windows::Foundation::IInspectable const &)
	{
		NOTEPADS_EDITOR_TRACE(publishTrace, WorkerPublish);
		if (_idleFinalized || _idleSuspended || !view.RetainsVisibleLayouts()) return;
		try {
			RefreshStyleData();
			view.UpdateVisibleLineLayouts(*this, vs.lineHeight, GetTextRectangle());
			const bool cacheRepair = view.llc.TakeDiscardedLeadingLayouts();
			const bool viewRepair = std::exchange(view.repaintLeadingLayouts, false);
			if (cacheRepair || viewRepair) Redraw();
			AutoSurface surface = [this] {
				NOTEPADS_EDITOR_TRACE(surfaceTrace, MeasurementSurface);
				return AutoSurface(this);
			}();
			if (!surface) return;
			XYPOSITION previewOriginX = static_cast<XYPOSITION>(xOffset);
			if (!BidirectionalR2L() && _viewportRestore) {
				// Scrollbar visibility can defer projection until the next XAML
				// layout turn. Prepare the requested viewport even before X moves.
				const double leading = _viewportRestore->documentLine >= 0 ? _viewportRestore->horizontalOffset : 0.0;
				previewOriginX = static_cast<XYPOSITION>(std::min<double>(INT_MAX / 2,
					std::round(leading * (_mainWrapper->LogicalDpi() / 96.0))));
			} else if (!BidirectionalR2L() && _displayViewport) {
				// A diff peer's retained intent may exceed this pane's extent.
				// Preview the projected pixels, preserving that separate intent.
				previewOriginX = static_cast<XYPOSITION>(ProjectHorizontalOffset(DisplayHorizontalOffset()));
			}
			(void)view.FinishLeadingLayoutsInIdle(*this, surface, vs, previewOriginX, GetTextRectangle().Width());
			auto completed = std::move(view.completedLeadingLines);
			const auto generation = view.backgroundLayoutGeneration;
			if (trackLineWidth && view.lineWidthMaxSeen > scrollWidth) {
				NOTEPADS_EDITOR_TRACE(widthTrace, WidthPublish);
				scrollWidth = view.lineWidthMaxSeen;
				SetScrollBars();
			}
			// Width publication may change the viewport. Drop newly hidden jobs
			// even when their repair rectangle would be clipped to nothing.
			view.UpdateVisibleLineLayouts(*this, vs.lineHeight, GetTextRectangle());
			// Dropping the last offscreen job also releases its provisional width.
			// Reconcile it before deciding that no more timer work remains.
			if (!view.HasPendingLeadingLayouts() && pendingWidthMeasure != WidthMeasure::none)
				OnWidenTimerTick({}, {});
			if (generation != view.backgroundLayoutGeneration && !completed.empty()) Redraw();
			for (const auto line : completed) {
				if (generation != view.backgroundLayoutGeneration) break;
				if (line < 0 || line >= pdoc->LinesTotal()) continue;
				const auto row = pcs->DisplayFromDoc(line);
				const auto y = DisplayRowY(row, vs.lineHeight);
				PRectangle rectangle = GetTextRectangle();
				const auto overlap = view.LinesOverlap() ? vs.lineOverlap : 0;
				rectangle.top = static_cast<XYPOSITION>(y) - overlap;
				rectangle.bottom = static_cast<XYPOSITION>(y) +
					static_cast<XYPOSITION>(pcs->GetHeight(line)) * vs.lineHeight + overlap;
				RedrawRect(rectangle);
			}
			const auto interval = std::chrono::milliseconds(view.HasPendingLeadingPreviewWork() ? 4 : 16);
			if (_layoutTimer.Interval() != interval) _layoutTimer.Interval(interval);
			if (!view.HasPendingLeadingLayouts() && !view.repaintLeadingLayouts) {
				_layoutTimer.Stop();
				if (generation == view.backgroundLayoutGeneration) {
					NOTEPADS_EDITOR_TRACE(readyTrace, LeadingLayoutsReady);
				}
			}
		} catch (...) {
			// Preserve failure state so the repair paint takes the exact path,
			// instead of recreating the same failing asynchronous request.
			view.FailPendingLeadingLayouts();
			_layoutTimer.Stop();
			Redraw();
		}
	}

	void ScintillaWinUI::ResumeIdleWork()
	{
		if (_idleFinalized) return;
		_idleSuspended = false;
		if (needIdleStyling || wrapPending.NeedsWrap() || workNeeded.items != WorkItems::none) SetIdle(true);
		if (view.HasPendingLeadingLayouts() || pendingWidthMeasure != WidthMeasure::none) QueueLeadingLayoutWork();
	}

	void ScintillaWinUI::StopTimers()
	{
		CancelSmoothScroll();
		view.CancelLeadingLayouts();
		view.llc.ClearVisibleLines();
		view.repaintLeadingLayouts = false;
		_redrawPendingLeadingLayouts = false;
		_idleSuspended = true;
		// Pending drags belong to this attachment, even if it is reloaded
		// before the other process finishes providing or accepting text.
		++_dragGeneration;
		for (const auto &dispatcherTimer : { _caretTimer, _scrollTimer, _widenTimer, _dwellTimer, _idleTimer, _layoutTimer })
		{
			try
			{
				dispatcherTimer.Stop();
			}
			catch (winrt::hresult_error const &error)
			{
				// A timer can already be closed when the dispatcher sends its
				// shutdown notification. Continue retiring the other resources.
				if (!::WinUIEditor::IsApartmentDisconnected(error.code())) throw;
			}
		}
	}

	bool ScintillaWinUI::SetVisibleLayoutRetention(bool enabled) noexcept
	{
		if (!enabled && (view.HasPendingLeadingLayouts() || view.repaintLeadingLayouts ||
			!view.completedLeadingLines.empty() || pendingWidthMeasure != WidthMeasure::none))
			_redrawPendingLeadingLayouts = true;
		if (!enabled) {
			try { _layoutTimer.Stop(); } catch (winrt::hresult_error const &) {}
		}
		view.SetVisibleLayoutRetention(enabled);
		if (enabled && pendingWidthMeasure != WidthMeasure::none) {
			try { QueueLeadingLayoutWork(); }
			catch (winrt::hresult_error const &) { _redrawPendingLeadingLayouts = true; }
		}
		// The virtual surface can retain its last paint while only host
		// visibility changes. Schedule paint to restart discarded idle work.
		return enabled && std::exchange(_redrawPendingLeadingLayouts, false);
	}

	// Todo: conflated with the incorrectly spelled version
	void ScintillaWinUI::Finalize()
	{
		StopTimers();
		ScintillaBase::Finalise();
		if (_tfDocumentManager)
		{
			_tfDocumentManager->Pop(TF_POPF_ALL);
			_tfThreadManager->Deactivate();
		}
		FinalizeAfterApartmentClosed();
		//DropRenderTarget(); // WinUI Todo
		/*::RevokeDragDrop(MainHWND());
		if (SUCCEEDED(hrOle)) {
			::OleUninitialize();
		}*/
		// WinUI Todo
	}

	void ScintillaWinUI::FinalizeAfterApartmentClosed() noexcept
	{
		view.CancelLeadingLayouts();
		view.llc.ClearVisibleLines();
		view.repaintLeadingLayouts = false;
		_redrawPendingLeadingLayouts = false;
		CancelSmoothScroll();
		_mainWrapper->SetScrollStarted({});
		_viewportRestore.reset();
		_displayViewport.reset();
		_horizontalViewport.reset();
		_compositionCount = 0;
		_idleFinalized = true;
		_idleSuspended = true;
		StopJournals();
		_coreTextComposition.reset();
		// Also used after normal owning-thread shutdown. Revocation removes
		// raw-this handlers before their source objects are released. Once
		// the apartment is gone, stopping timers or calling TSF on that
		// thread is impossible; only native/COM reference retirement remains.
		if (const auto surface{ _mainWrapper->VsisNative() })
		{
			// This native COM method returns an HRESULT when the surface is
			// disconnected; it does not make a projected XAML/dispatcher call.
			surface->RegisterForUpdatesNeeded(nullptr);
		}
		_caretTickRevoker.revoke();
		_scrollTickRevoker.revoke();
		_widenTickRevoker.revoke();
		_dwellTickRevoker.revoke();
		_idleTickRevoker.revoke();
		_layoutTickRevoker.revoke();
		_textRequestedRevoker.revoke();
		_selectionRequestedRevoker.revoke();
		_focusRemovedRevoker.revoke();
		_textUpdatingRevoker.revoke();
		_selectionUpdatingRevoker.revoke();
		_formatUpdatingRevoker.revoke();
		_layoutRequestedRevoker.revoke();
		_compositionStartedRevoker.revoke();
		_compositionCompletedRevoker.revoke();
		_inputLanguageChangedRevoker.revoke();
		// The finalized guards also suppress legacy TSF callbacks: disabling
		// CoreText must not redirect a late focus event to the legacy manager.
		_tsfCore = false;
		_editContext = nullptr;
		_tfDocumentManager = nullptr;
		_tfThreadManager = nullptr;
		_tfContext = nullptr;
		_sinkUnk = nullptr;
		_tfTextStoreACPSink = nullptr;
	}

	// TSF WinRT

	void ScintillaWinUI::OnTextRequested(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextTextRequestedEventArgs const &args)
	{
		if (!TsfCoreLock(READONLY))
		{
			return;
		}

		WCHAR text[128];
		ULONG retText;
		TS_RUNINFO runs[33];
		ULONG retRuns;
		LONG next{ args.Request().Range().StartCaretPosition };
		LONG end{ std::min(args.Request().Range().EndCaretPosition, static_cast<int32_t>(DocPositionToAcp(pdoc->Length()))) };
		std::wstringstream str{};
		while (next < end)
		{
			if (FAILED(GetText(next, end, text, 128, &retText, runs, 33, &retRuns, &next)))
			{
				TsfCoreUnlock();

				return;
			}
			str << std::wstring_view{ text, retText };
		}
		args.Request().Text(str.str());

		TsfCoreUnlock();
	}

	void ScintillaWinUI::OnSelectionRequested(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextSelectionRequestedEventArgs const &args)
	{
		if (!TsfCoreLock(READONLY))
		{
			return;
		}

		TS_SELECTION_ACP textSelection;
		ULONG sels;
		if (SUCCEEDED(GetSelection(TF_DEFAULT_SELECTION, 1, &textSelection, &sels)) && sels == 1)
		{
			args.Request().Selection(winrt::Windows::UI::Text::Core::CoreTextRange{ textSelection.acpStart, textSelection.acpEnd });
		}

		TsfCoreUnlock();
	}

	void ScintillaWinUI::OnFocusRemoved(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::Foundation::IInspectable const &/*args*/)
	{
		SetFocusState(false);
	}

	void ScintillaWinUI::OnTextUpdating(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextTextUpdatingEventArgs const &args)
	{
		args.Result(winrt::Windows::UI::Text::Core::CoreTextTextUpdatingResult::Failed);
		if (!TsfCoreLock(READWRITE))
		{
			return;
		}

		const auto range = args.Range();
		const auto selection = args.NewSelection();
		const auto text = args.Text();
		const auto oldLength = DocPositionToAcp(pdoc->Length());
		TextStoreConversions::Replacement replacement{};
		if (!TryTextStoreReplacement(oldLength, range.StartCaretPosition, range.EndCaretPosition, text.size(), replacement) ||
			!TextStoreConversions::ValidRange(selection.StartCaretPosition, selection.EndCaretPosition, replacement.length)) {
			TsfCoreUnlock();
			return;
		}
		TS_TEXTCHANGE chg{};
		const auto hr{ SetText(0, range.StartCaretPosition, range.EndCaretPosition, text.c_str(), text.size(), &chg) };
		if (FAILED(hr)) {
			TsfCoreUnlock();
			return;
		}

		LONG start{ selection.StartCaretPosition };
		LONG end{ selection.EndCaretPosition };
		LONG documentEnd = 0;
		bool validSelection = TextStoreConversions::TryAcp(DocPositionToAcp(pdoc->Length()), documentEnd);

		if (_multiCorrect != 0 && start == _multiInsert)
		{
			validSelection = validSelection && TextStoreConversions::TryAcpAdd(start, _multiCorrect, start) &&
				TextStoreConversions::TryAcpAdd(end, _multiCorrect, end);

			// Todo: Figure out which parts actually changed instead of doing the WHOLE document
			// Notify selection instead does not work
			if (validSelection && TextStoreConversions::ValidRange(start, end, documentEnd))
				sender.NotifyTextChanged({ 0, documentEnd }, 0, { start, end });
		}
		_multiInsert = 0;
		_multiCorrect = 0;
		validSelection = validSelection && TextStoreConversions::ValidRange(start, end, documentEnd);
		if (validSelection) SetTextStoreSelection(AcpToDocPosition(start), AcpToDocPosition(end));
		else {
			// The text was already accepted. Keep the native edit's selection
			// and resynchronize it instead of reporting the whole edit as failed.
			TS_SELECTION_ACP current{};
			ULONG fetched = 0;
			if (SUCCEEDED(GetSelection(TS_DEFAULT_SELECTION, 1, &current, &fetched)) && fetched == 1)
				sender.NotifySelectionChanged({ current.acpStart, current.acpEnd });
		}

		args.Result(winrt::Windows::UI::Text::Core::CoreTextTextUpdatingResult::Succeeded);

		// The update is fully applied before queued UI observers run. Recovery
		// may checkpoint visible preedit between keys, while undo still treats
		// the whole composition as one action. Preserve any caller's outer group.
		if (_journal && _coreTextComposition && pdoc->UndoSequenceDepth() == 1)
			_journal->CompleteEdit();
		TsfCoreUnlock();
	}

	void ScintillaWinUI::OnSelectionUpdating(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextSelectionUpdatingEventArgs const &args)
	{
		if (!TsfCoreLock(READWRITE))
		{
			return;
		}

		TS_SELECTION_ACP textSelection;
		textSelection.acpStart = args.Selection().StartCaretPosition;
		textSelection.acpEnd = args.Selection().EndCaretPosition;
		textSelection.style.ase = TS_AE_END; // Todo: Figure out how to set this
		// Docs say "StartCaretPosition must always be less than or equal to the EndCaretPosition"
		// so it does not work like Scintilla, where they can be flipped
		textSelection.style.fInterimChar = 0; // Todo: Figure out how to set this
		const auto hr{ SetSelection(1, &textSelection) };
		args.Result(SUCCEEDED(hr)
			? winrt::Windows::UI::Text::Core::CoreTextSelectionUpdatingResult::Succeeded
			: winrt::Windows::UI::Text::Core::CoreTextSelectionUpdatingResult::Failed);

		TsfCoreUnlock();
	}

	void ScintillaWinUI::OnFormatUpdating(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextFormatUpdatingEventArgs const &/*args*/)
	{
	}

	void ScintillaWinUI::OnLayoutRequested(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextLayoutRequestedEventArgs const &args)
	{
		NOTEPADS_EDITOR_TRACE(tsfTrace, TsfLayoutRequested);
		if (!TsfCoreLock(READONLY))
		{
			return;
		}

		RECT textRect;
		BOOL clipped;
		// Normally get cookie by GetActiveView, but it is hardcoded to 0 anyway
		if (SUCCEEDED(GetTextExt(0, args.Request().Range().StartCaretPosition, args.Request().Range().EndCaretPosition, &textRect, &clipped)))
		{
			// LayoutBoundsVisualPixels on Windows 1809+ should be useful but causes a crash
			args.Request().LayoutBounds().TextBounds(winrt::Windows::Foundation::Rect{ static_cast<float>(textRect.left), static_cast<float>(textRect.top), static_cast<float>(textRect.right - textRect.left), static_cast<float>(textRect.bottom - textRect.top) });
		}

		RECT screenRect;
		if (SUCCEEDED(GetScreenExt(0, &screenRect)))
		{
			args.Request().LayoutBounds().ControlBounds(winrt::Windows::Foundation::Rect{ static_cast<float>(screenRect.left), static_cast<float>(screenRect.top), static_cast<float>(screenRect.right - screenRect.left), static_cast<float>(screenRect.bottom - screenRect.top) });
		}

		// Todo: Make a helper method for converting RECT to Windows.Foundation.Rect

		TsfCoreUnlock();
	}

	void ScintillaWinUI::OnCompositionStarted(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextCompositionStartedEventArgs const &/*args*/)
	{
		BOOL ok;
		OnStartComposition(nullptr, &ok);
	}

	void ScintillaWinUI::OnCompositionCompleted(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextCompositionCompletedEventArgs const &/*args*/)
	{
		OnEndComposition(nullptr);
	}

	void ScintillaWinUI::OnInputLanguageChanged(winrt::Windows::UI::Text::Core::CoreTextServicesManager const &, winrt::Windows::Foundation::IInspectable const &)
	{
		// A profile switch precedes the old IME's completion notification. Mark
		// only its active transaction; never delete a previously committed edit.
		// Shift/Enter may explicitly commit Latin text before this event arrives.
		if (IsComposing() && _coreTextComposition) _coreTextComposition->cancel = true;
	}

	void ScintillaWinUI::CompleteCoreTextComposition()
	{
		// Retire the event-owned state before undo notifications can reenter us.
		// The local owner keeps the group open until rollback and selection finish.
		const auto composition = std::move(_coreTextComposition);
		if (!composition) return;
		if (composition->cancel && composition->undoStart >= 0 &&
			pdoc->IsCollectingUndo() && !pdoc->IsReadOnly() &&
			pdoc->UndoCurrent() > composition->undoStart) {
			// Reuse retained native edit records rather than copying the selected
			// text (which may be large). TentativeUndo also discards the cancelled
			// tail: Redo must not resurrect an unconfirmed composition.
			pdoc->SetUndoTentative(composition->undoStart);
			pdoc->TentativeUndo();
			sel = std::move(composition->originalSelection);
			ContainerNeedsUpdate(Update::Selection);
			Redraw();
			ClaimSelection();
		}
	}

	void ScintillaWinUI::FinishCoreTextComposition()
	{
		if (!_tsfCore || !IsComposing()) return;
		// CoreText has no terminate-composition API. Leave and re-enter its
		// focus scope before invalidating the document or its undo history.
		// Do not attempt that reentrantly while a text-service edit is in flight.
		if (HasTextStoreLock()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		const bool focused = hasFocus;
		SetFocusState(false);
		if (focused) SetFocusState(true);
	}

	void ScintillaWinUI::OnCaretTimerTick(winrt::Windows::Foundation::IInspectable const &/*sender*/, winrt::Windows::Foundation::IInspectable const &/*args*/)
	{
		TickFor(TickReason::caret);
	}

	void ScintillaWinUI::OnScrollTimerTick(winrt::Windows::Foundation::IInspectable const &/*sender*/, winrt::Windows::Foundation::IInspectable const &/*args*/)
	{
		TickFor(TickReason::scroll);
	}

	void ScintillaWinUI::OnWidenTimerTick(winrt::Windows::Foundation::IInspectable const &/*sender*/, winrt::Windows::Foundation::IInspectable const &/*args*/)
	{
		if (_idleFinalized) return;
		if (_idleSuspended || !view.RetainsVisibleLayouts()) {
			_redrawPendingLeadingLayouts |= pendingWidthMeasure != WidthMeasure::none;
			FineTickerCancel(TickReason::widen);
			return;
		}
		if (_displayViewport || (BidirectionalR2L() && !Wrapping())) {
			// RTL and diff viewports project retained intent after measuring. The
			// ordinary width tick clamps first, which would look like user input.
			FineTickerCancel(TickReason::widen);
			Redraw();
		} else {
			TickFor(TickReason::widen);
		}
	}

	void ScintillaWinUI::OnDwellTimerTick(winrt::Windows::Foundation::IInspectable const &/*sender*/, winrt::Windows::Foundation::IInspectable const &/*args*/)
	{
		TickFor(TickReason::dwell);
	}

	// TSF COM

	// See http://web.archive.org/web/20091003084412/http://msdn.microsoft.com/en-us/magazine/cc187238.aspx
	// https://github.com/chromium/chromium/blob/main/ui/base/ime/win/tsf_text_store.cc

	IFACEMETHODIMP ScintillaWinUI::AdviseSink(REFIID riid, IUnknown *punk, DWORD dwMask)
	{
		HRESULT	hr;
		winrt::com_ptr<IUnknown> punkID;

		// Determine if the sink interface exists.
		// Get the pointer to the IUnknown interface and check if the IUnknown
		// pointer is the same as a pointer to an existing sink.
		// If the sink exists, update the existing sink with the
		// dwMask parameters passed to this method.
		hr = punk->QueryInterface(IID_IUnknown, (LPVOID *)&punkID);

		if (FAILED(hr))
		{
			return E_INVALIDARG;
		}

		if (!!_sinkUnk && punkID == _sinkUnk)
		{
			_textStoreSinkMask = dwMask;
			return S_OK;
		}
		if (!!_tfTextStoreACPSink) // if we already have a sink, we can't add another one.
		{
			return CONNECT_E_ADVISELIMIT;
		}

		// If the sink does not exist, do the following:
		// 1. Install a new sink.
		// 2. Keep the pointer to the IUnknown interface to uniquely
		//	  identify this advise sink.
		// 3. Set the dwMask parameter of this new sink to the dwMask
		//    parameters passed to this method.

		if (IsEqualIID(riid, IID_ITextStoreACPSink))
		{
			punk->QueryInterface(IID_ITextStoreACPSink, _tfTextStoreACPSink.put_void());
			_sinkUnk = punkID;
			_textStoreSinkMask = dwMask;

			hr = S_OK;
		}
		else
		{
			hr = E_INVALIDARG; // we only support IID_ITextStoreACPSink
		}
		return hr;
	}

	bool ScintillaWinUI::TsfCoreLock(DWORD lock)
	{
		if (_lock == NONE)
		{
			_lock = static_cast<LockTypes>(lock);
			return true;
		}
		return false;
	}

	void ScintillaWinUI::TsfCoreUnlock()
	{
		ProcessQueues();

		_lock = NONE;
	}

	IFACEMETHODIMP ScintillaWinUI::UnadviseSink(IUnknown *)
	{
		return E_NOTIMPL;
	}

	IFACEMETHODIMP ScintillaWinUI::RequestLock(DWORD dwLockFlags, HRESULT *phrSession)
	{
		if (phrSession == NULL)
		{
			return E_INVALIDARG;
		}
		if (_tfTextStoreACPSink == nullptr)
		{
			return E_UNEXPECTED;
		}
		/*if (!MainHWND())
		{
			return E_FAIL; // WinUI Todo
		}*/

		HRESULT hr = S_OK;
		*phrSession = E_FAIL;

		if (_lock != NONE)
		{
			// The document is locked, therefore since lock re-entrancy is not allowed
			// we reject synchronous lock requests and postpone asynchronous ones.
			if (dwLockFlags & TS_LF_SYNC)
			{
				// TS_E_SYNCHRONOUS means "the document can not be locked synchronously"
				*phrSession = TS_E_SYNCHRONOUS;
			}
			else if (_lockAsync == NONE &&
				(_lock == READONLY) &&
				(dwLockFlags & TS_LF_READWRITE) == TS_LF_READWRITE)
			{
				// While in a synch read-only lock, we allow one asynch read-write request.
				// It'll be postponed until the read-only session is over.
				*phrSession = TS_S_ASYNC;
				_lockAsync = READWRITE;
			}
			else
			{
				*phrSession = E_FAIL;
				hr = E_FAIL;
			}
		}
		else
		{
			if (dwLockFlags & (TS_LF_READWRITE & ~TS_LF_READ))
			{
				ImeEndComposition();
			}

			// Lock it and give it to the manager.
			_lock = static_cast<LockTypes>(dwLockFlags & TS_LF_READWRITE);

			*phrSession = _tfTextStoreACPSink->OnLockGranted(_lock);

			while (_lockAsync && _tfTextStoreACPSink != NULL)
			{
				// Grant the pending async read/write lock if there's one.
				_lock = _lockAsync;
				_lockAsync = NONE;
				_tfTextStoreACPSink->OnLockGranted(_lock);
			}

			_multiInsert = 0;
			_multiCorrect = 0; // Todo: Should we update text if this is set? Arguably yes, based on how TSFCore does it. Check the log and see what GetText is called. Maybe not? Lots of queued notifications

			ProcessQueues();

			_lock = NONE;
		}

		return hr;
	}

	void ScintillaWinUI::ProcessQueues()
	{
		while (!msgq.empty())
		{
#ifdef EnableTsfDebugMessages
			DebugOut(L"Processing Queued Message\n");
#endif
			ProcessMessage(msgq.front());
			msgq.pop();
		}
		_fromNotifyQueue = true;
		while (!notifyq.empty())
		{
#ifdef EnableTsfDebugMessages
			DebugOut(L"Processing Queued Notification\n");
#endif
			ProcessMessage(notifyq.front());
			notifyq.pop();
		}
		_fromNotifyQueue = false;
	}

	IFACEMETHODIMP ScintillaWinUI::GetStatus(TS_STATUS *pdcs)
	{
		if (!pdcs)
		{
			return E_INVALIDARG;
		}
		pdcs->dwStaticFlags = multipleSelection ? TF_SS_DISJOINTSEL : 0; // Todo: if multipleSelection changes, will this be a problem because it is a static flag? // Scintilla doesn't support regions, disjoint selections, etc.
		pdcs->dwDynamicFlags = pdoc->IsReadOnly() ? TS_SD_READONLY : 0; // Todo: TS_SS_TKBAUTOCORRECTENABLE, TS_SS_TKBPREDICTIONENABLE?
		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::QueryInsert(LONG acpTestStart, LONG acpTestEnd, ULONG /*cch*/, LONG *pacpResultStart, LONG *pacpResultEnd)
	{
		if (pacpResultStart == 0 || pacpResultEnd == 0)
		{
			return E_INVALIDARG;
		}
		if (_lock == NONE)
			return TS_E_NOLOCK;

		if ((acpTestStart < 0) || (acpTestStart > acpTestEnd) ||
			(acpTestEnd > DocPositionToAcp(pdoc->Length())))
		{
			return E_INVALIDARG;
		}

		// ACP offsets count UTF-16 units, while the document stores UTF-8 bytes.
		// A surrogate midpoint snaps forward to the next character boundary;
		// rounding both endpoints in the same direction keeps the range ordered.
		*pacpResultStart = static_cast<LONG>(DocPositionToAcp(AcpToDocPosition(acpTestStart)));
		*pacpResultEnd = static_cast<LONG>(DocPositionToAcp(AcpToDocPosition(acpTestEnd)));

		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::GetSelection(ULONG ulIndex, ULONG ulCount, TS_SELECTION_ACP *pSelection, ULONG *pcFetched)
	{
		if (pSelection == 0 || pcFetched == 0)
		{
			return E_INVALIDARG;
		}
		if (_lock == NONE)
		{
			return TS_E_NOLOCK;
		}
		// we only have one selection, so if you ask for more than one, fail.
		if (ulIndex != 0 && ulIndex != TF_DEFAULT_SELECTION)
		{
			return E_INVALIDARG;
		}
		*pcFetched = 0;
		if (ulCount == 0)
		{
			return S_OK;
		}
		auto &range{ sel.RangeMain() };
		LONG caretAcp = 0, anchorAcp = 0;
		if (!TextStoreConversions::TryAcp(DocPositionToAcp(range.caret.Position()), caretAcp) ||
			!TextStoreConversions::TryAcp(DocPositionToAcp(range.anchor.Position()), anchorAcp)) return TS_E_INVALIDPOS;
		if (range.caret < range.anchor)
		{
			pSelection->acpStart = caretAcp;
			pSelection->acpEnd = anchorAcp;
			pSelection->style.ase = caret.active ? TS_AE_START : TS_AE_NONE;
		}
		else
		{
			pSelection->acpStart = anchorAcp;
			pSelection->acpEnd = caretAcp;
			pSelection->style.ase = caret.active ? TS_AE_END : TS_AE_NONE;
		}
		pSelection->style.fInterimChar = 0;
		*pcFetched = 1;
#ifdef EnableTsfDebugMessages
		DebugOut(L"GetSelection, ACP: %d, Sci: %d; ACP: %d, Sci: %d, Mode: %d\n", DocPositionToAcp(SelectionStart().Position()), SelectionStart().Position(), DocPositionToAcp(SelectionEnd().Position()), SelectionEnd().Position(), pSelection->style.ase);
#endif
		return S_OK;
	}

	void ScintillaWinUI::SetTextStoreSelection(Sci::Position caretPosition, Sci::Position anchorPosition)
	{
		// TSF selections contain logical positions, without a bidi visual edge.
		// An echoed selection must keep the edge chosen by navigation or typing.
		SelectionPosition nextCaret(caretPosition);
		SelectionPosition nextAnchor(anchorPosition);
		const auto &current = sel.RangeMain();
		// An exact echo carries no new visual information. In particular, do
		// not reproject completed rectangle edits away from their row carets.
		if (caretPosition == current.caret.Position() && anchorPosition == current.anchor.Position())
			return;
		CancelSmoothScroll();
		if (caretPosition == current.caret.Position())
			nextCaret.SetTrailingEdge(current.caret.TrailingEdge());
		if (anchorPosition == current.anchor.Position())
			nextAnchor.SetTrailingEdge(current.anchor.TrailingEdge());
		__super::SetSelection(nextCaret, nextAnchor);
	}

	IFACEMETHODIMP ScintillaWinUI::SetSelection(ULONG ulCount, const TS_SELECTION_ACP *pSelection)
	{
		// UTF-16 idea
		if (pSelection == 0)
		{
			return E_INVALIDARG;
		}
		if (_lock != READWRITE)
		{
			return TS_E_NOLOCK;
		}
		// we only have one selection, so if you ask for more than one, fail.
		if (ulCount != 1)
		{
			return E_INVALIDARG;
		}

		// Comments somewhat out of date
		// Not sure about combos (e.g. multi-tone emojis)
		// DebugOut below is wrong
		// I think this only seems to not work because the other methods are not changed yet
		// Todo: Make work for selection end

		// The version with NextPosition does not work with 4 byte UTF-16 chars!
		// The CountUTF16 one does, but is insanely slow (think 10 minutes to insert in a file of this size)

		auto start{ pSelection->acpStart };
		auto end{ pSelection->acpEnd };

		if (_multiCorrect != 0 && start == _multiInsert)
		{
			if (!TextStoreConversions::TryAcpAdd(start, _multiCorrect, start) ||
				!TextStoreConversions::TryAcpAdd(end, _multiCorrect, end)) return TS_E_INVALIDPOS;
		}
		if (!TextStoreConversions::ValidRange(start, end, DocPositionToAcp(pdoc->Length()))) return TS_E_INVALIDPOS;

		switch (pSelection->style.ase)
		{
		case TsActiveSelEnd::TS_AE_START:
			SetTextStoreSelection(AcpToDocPosition(start), AcpToDocPosition(end));
			break;
		case TsActiveSelEnd::TS_AE_NONE:
			//DropCaret();
			//[[fallthrough]];
		case TsActiveSelEnd::TS_AE_END:
			SetTextStoreSelection(AcpToDocPosition(end), AcpToDocPosition(start));
			break;
		}
#ifdef EnableTsfDebugMessages
		DebugOut(L"SetSelection, ACP: %d, Sci: %d; ACP: %d, Sci: %d; Mode: %d\n", start, AcpToDocPosition(start), end, AcpToDocPosition(end), pSelection->style.ase);
#endif
		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::GetText(LONG acpStart, LONG acpEnd, WCHAR *pchPlain, ULONG cchPlainReq, ULONG *pcchPlainRet, TS_RUNINFO *prgRunInfo, ULONG cRunInfoReq, ULONG *pcRunInfoRet, LONG *pacpNext)
	{
#ifdef EnableTsfDebugMessages
		DebugOut(L"GetText: %d_%d\n", acpStart, acpEnd);
#endif

		if (_lock == NONE)
		{
			return TS_E_NOLOCK;
		}

		LONG lastAcp = 0;
		if (!TextStoreConversions::TryAcp(DocPositionToAcp(pdoc->Length()), lastAcp)) return TS_E_INVALIDPOS;

		// acpEnd can be -1, initialize it properly.
		if (acpEnd == -1)
		{
			acpEnd = lastAcp;
		}

		if ((acpStart < 0) || (acpStart > acpEnd) || (acpEnd > lastAcp))
		{
			return TF_E_INVALIDPOS;
		}

		// Validate plain text buffers
		bool fDoPlainText = cchPlainReq > 0;
		if (fDoPlainText && (pchPlain == NULL || pcchPlainRet == NULL))
		{
			return E_INVALIDARG;
		}

		// Validate text run buffers
		bool fDoTextRun = cRunInfoReq > 0;
		if ((prgRunInfo == NULL || pcRunInfoRet == NULL))
		{
			return E_INVALIDARG;
		}

		// Validate window
		// WinUI Todo
		//if (!MainHWND())
			//return E_FAIL;

			// Limit request to size of internal buffers
#define MAX_RUN 128
		if (cchPlainReq > MAX_RUN)
		{
			cchPlainReq = MAX_RUN;
		}

		*pacpNext = acpStart;
		*pcchPlainRet = 0;
		*pcRunInfoRet = 0;

		if (fDoPlainText || fDoTextRun)
		{
			const UINT codePage{ static_cast<UINT>(IsUnicodeMode() ? CP_UTF8 : pdoc->dbcsCodePage) };

			prgRunInfo->type = TS_RT_PLAIN;
			prgRunInfo->uCount = 0;
			ULONG cchFetched(0);
			ULONG cRunsFetched(1);
			bool acpStartWithinSurrogatePair;
			const auto startPos{ AcpToDocPosition(acpStart, &acpStartWithinSurrogatePair) };
			bool acpEndWithinSurrogatePair;
			const auto endPos{ AcpToDocPosition(acpEnd, &acpEndWithinSurrogatePair) };
			bool fProtectionActive = vs.ProtectionActive();

			auto iPos{ startPos };

			if (iPos < endPos)
			{
				// IMEs can request an ACP that is within a surrogate pair, so special handling is needed
				// to insert half the character (two bytes of four) at the ends of the requested string
				if (acpStartWithinSurrogatePair && cchPlainReq > 0 && iPos - 3 > 0 && pdoc->LenChar(iPos - 4) == 4)
				{
					char narrowChar[4];
					for (auto i{ 0 }; i < 4; i++)
					{
						narrowChar[i] = pdoc->CharAt(iPos - 4 + i);
					}

					wchar_t wideChar[2];
					const auto wideCharSize{ MultiByteToWideChar(codePage, 0, narrowChar, 4, wideChar, 2) };
					if (wideCharSize == 2)
					{
						pchPlain[0] = wideChar[1];

						pchPlain++;
						cchPlainReq--;
						cchFetched++;

						const auto runType{ vs.styles[pdoc->StyleAt(iPos - 4)].IsProtected() ? TsRunType::TS_RT_HIDDEN : TsRunType::TS_RT_PLAIN };
						if (prgRunInfo->type == runType || cRunInfoReq == 0)
						{
							prgRunInfo->uCount++;
						}
						else
						{
							prgRunInfo++;
							cRunsFetched++;
							cRunInfoReq--;
							prgRunInfo->type = runType;
							prgRunInfo->uCount = 1;
						}
					}
				}

				// Scintilla supports folds (to hide unnecessary text). If we're requesting text that's either invisible
				// or unchangable, mark it hidden.
				// Todo: Consider marking unchangable text as visible & failing any SetText operations that cover unchangeable text
				if (fProtectionActive && vs.styles[pdoc->StyleAt(iPos)].IsProtected())
				{
					prgRunInfo->type = TS_RT_HIDDEN;
				}

				char text[MAX_RUN];	// Enough to handle an entire run of text
				// Go until we run out of space in the output buffers or we run out of text
				while (cchPlainReq > 0 && cRunInfoReq > 0 && iPos < endPos && (!acpEndWithinSurrogatePair || iPos < endPos - 4))
				{
					const auto multiByteCharSize{ pdoc->LenChar(iPos) };

					for (auto i{ 0 }; i < multiByteCharSize; i++)
					{
						text[i] = pdoc->CharAt(iPos + i);
					}
					const auto wideCharSize{ MultiByteToWideChar(codePage, 0, text, multiByteCharSize, pchPlain, cchPlainReq) }; // Todo: What are all the overloads of this method in this class?
					if (wideCharSize == 0 && GetLastError() == ERROR_INSUFFICIENT_BUFFER)
					{
						break;
					}
					pchPlain += wideCharSize;
					cchPlainReq -= wideCharSize;
					cchFetched += wideCharSize;

					auto runType{ TsRunType::TS_RT_PLAIN };
					if (fProtectionActive && vs.styles[pdoc->StyleAt(iPos)].IsProtected())
					{
						runType = TsRunType::TS_RT_HIDDEN;
					}
					// Update runs
					if (prgRunInfo->type == runType)
					{
						prgRunInfo->uCount += wideCharSize;
					}
					else
					{
						prgRunInfo++;
						cRunsFetched++;
						cRunInfoReq--;
						prgRunInfo->type = runType;
						prgRunInfo->uCount = wideCharSize;
					}
					iPos += multiByteCharSize;
				}

				if (acpEndWithinSurrogatePair && cchPlainReq > 0 && iPos + 3 < endPos && pdoc->LenChar(iPos) == 4)
				{
					char narrowChar[4];
					for (auto i{ 0 }; i < 4; i++)
					{
						narrowChar[i] = pdoc->CharAt(iPos + i);
					}

					wchar_t wideChar[2];
					const auto wideCharSize{ MultiByteToWideChar(codePage, 0, narrowChar, 4, wideChar, 2) };
					if (wideCharSize == 2)
					{
						pchPlain[0] = wideChar[0];

						pchPlain++;
						cchPlainReq--;
						cchFetched++;

						const auto runType{ vs.styles[pdoc->StyleAt(iPos)].IsProtected() ? TsRunType::TS_RT_HIDDEN : TsRunType::TS_RT_PLAIN };
						if (prgRunInfo->type == runType || cRunInfoReq == 0)
						{
							prgRunInfo->uCount++;
						}
						else
						{
							prgRunInfo++;
							cRunsFetched++;
							cRunInfoReq--;
							prgRunInfo->type = runType;
							prgRunInfo->uCount = 1;
						}
					}
				}

				*pacpNext = cchFetched + acpStart;
				*pcchPlainRet = cchFetched;
				*pcRunInfoRet = cRunsFetched;
			}
			else if (fProtectionActive && vs.styles[pdoc->StyleAt(iPos)].IsProtected())
			{
				prgRunInfo->type = TS_RT_HIDDEN;
			}
		}
		return S_OK;
	}

	bool ScintillaWinUI::TryTextStoreReplacement(Sci::Position documentLength, LONG start, LONG end, ULONG length,
		TextStoreConversions::Replacement &result)
	{
		return TextStoreConversions::TryInputReplacement(*pdoc, sel, inOverstrike, documentLength, start, end, length,
			[this](LONG acp, bool *withinSurrogatePair) { return AcpToDocPosition(acp, withinSurrogatePair); }, result);
	}

	IFACEMETHODIMP ScintillaWinUI::SetText(DWORD /*dwFlags*/, LONG acpStart, LONG acpEnd, const WCHAR *pchText, ULONG cch, TS_TEXTCHANGE *pChange)
	{
		TextStoreConversions::TextChangeResult result{};
		const auto hr = SetTextWithResult(acpStart, acpEnd, pchText, cch, result);
		if (SUCCEEDED(hr) && pChange) *pChange = result.change;
		return hr;
	}

	HRESULT ScintillaWinUI::SetTextWithResult(LONG acpStart, LONG acpEnd, const WCHAR *pchText, ULONG cch,
		TextStoreConversions::TextChangeResult &result)
	{
		// Todo: Problem with inserting characters like Right Single Quotation Mark
		// Todo: Problems with Cyrillic Small Letter Short I (cursor in wrong spot + same problem as above)

		if (pchText == 0)
		{
			return E_POINTER;
		}
		if (_lock != READWRITE)
		{
			return TS_E_NOLOCK;
		}
		if (pdoc->IsReadOnly())
		{
			return TS_E_READONLY;
		}

		const auto documentLength = DocPositionToAcp(pdoc->Length());
		TextStoreConversions::Replacement replacement{};
		if (!TryTextStoreReplacement(documentLength, acpStart, acpEnd, cch, replacement)) return TS_E_INVALIDPOS;

		// Begin on the first accepted edit, not the start notification: an IME
		// can start while a read lease temporarily prevents document mutations.
		if (_tsfCore && IsComposing() && !_coreTextComposition) _coreTextComposition = std::make_unique<CoreTextComposition>(pdoc, sel);

		const auto startPos{ AcpToDocPosition(acpStart) };
		const auto endPos{ AcpToDocPosition(acpEnd) };

		const auto utf16Len{ pdoc->CountUTF16(startPos, endPos) + replacement.overwritten };
		Sci::Position actualEnd{ replacement.end };
		_multiInsert = 0;
		_multiCorrect = 0;
		if (cch == 0)
		{
			pdoc->DeleteChars(startPos, endPos - startPos);
		}
		else
		{
			const auto text{ EncodeWString({ pchText, cch }) };
			// A replacement interval has no caret orientation. Keep existing
			// row anchors when it describes the main selection we already own.
			const auto &current = sel.RangeMain();
			if (startPos != current.Start().Position() || endPos != current.End().Position())
				SetTextStoreSelection(startPos, endPos);
			try
			{
				InsertCharacter(text, Scintilla::CharacterSource::DirectInput);
			}
			catch (std::runtime_error const &)
			{
				// Todo: this catches in error in trying to convert some longer strings into UTF-32
				// This is not ideal and InsertCharacter should probably be replaced with a custom method based off it
			}
			// Rectangle islands coalesce into one insertion per row, and
			// overtype also deletes at empty row carets. Use the completed edit,
			// not a forecast based on how many selection ranges it started with.
			actualEnd = DocPositionToAcp(sel.MainCaret());
			_multiInsert = replacement.end;
			_multiCorrect = actualEnd - _multiInsert;
		}

		if (!TextStoreConversions::TryTextChange(documentLength, acpEnd, actualEnd, utf16Len, cch, result)) return E_FAIL;
#ifdef EnableTsfDebugMessages
		DebugOut(L"SetText, Start: %d, Old End: %d, New End: %d\n", result.change.acpStart, result.change.acpOldEnd, result.change.acpNewEnd);
#endif

		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::GetFormattedText(LONG, LONG, IDataObject **)
	{
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::GetEmbedded(LONG, const GUID &, const IID &, IUnknown **)
	{
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::QueryInsertEmbedded(const GUID */*pguidService*/, const FORMATETC */*pFormatEtc*/, BOOL *pfInsertable)
	{
		if (!pfInsertable)
		{
			return E_INVALIDARG;
		}

		// We don't support embedded objects
		*pfInsertable = FALSE;
		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::InsertEmbedded(DWORD /*dwFlags*/, LONG /*acpStart*/, LONG /*acpEnd*/, IDataObject *pDataObject, TS_TEXTCHANGE */*pChange*/)
	{
		if (!pDataObject)
		{
			return E_INVALIDARG;
		}
		// We don't support embedded objects
		return TS_E_FORMAT;
	}

	IFACEMETHODIMP ScintillaWinUI::InsertTextAtSelection(DWORD dwFlags, const WCHAR *pchText, ULONG cch, LONG *pacpStart, LONG *pacpEnd, TS_TEXTCHANGE *pChange)
	{
		if (pChange == 0)
			return E_POINTER;
		if ((dwFlags & TS_IAS_QUERYONLY) || !(dwFlags & TS_IAS_NOQUERY))
		{
			if (!pacpStart || !pacpEnd)
				return E_POINTER;
		}
		if (_lock != READWRITE)
			return TS_E_NOLOCK;
		if (pdoc->IsReadOnly())
			return TS_E_READONLY;

		TS_SELECTION_ACP acpSelection;
		ULONG cFetched(0);
		HRESULT hr = S_OK;

		hr = GetSelection(TS_DEFAULT_SELECTION, 1, &acpSelection, &cFetched);
		if (hr != S_OK)
			return hr;

		LONG acpResultStart;
		LONG acpResultEnd;
		hr = QueryInsert(acpSelection.acpStart, acpSelection.acpEnd, cch,
			&acpResultStart, &acpResultEnd);

		if (hr != S_OK)
			return hr;

		if (dwFlags & TS_IAS_QUERYONLY)
		{
			// Query only, return data
			*pacpStart = acpResultStart;
			*pacpEnd = acpResultEnd;
			return S_OK;
		}
		if (pchText == 0)
		{
			return E_POINTER;
		}
		TextStoreConversions::TextChangeResult result{};
		hr = SetTextWithResult(acpResultStart, acpResultEnd, pchText, cch, result);

		if (hr != S_OK)
			return hr;

		*pChange = result.change;
		if (!(dwFlags & TS_IAS_NOQUERY) && pChange)
		{
			*pacpStart = result.insertionStart;
			*pacpEnd = result.change.acpNewEnd;
			SelectionPosition position(AcpToDocPosition(result.change.acpNewEnd));
			if (position.Position() == sel.MainCaret())
				position.SetTrailingEdge(sel.RangeMain().caret.TrailingEdge());
			SetEmptySelection(position);
		}
		return hr;
	}

	IFACEMETHODIMP ScintillaWinUI::InsertEmbeddedAtSelection(DWORD, IDataObject *, LONG *, LONG *, TS_TEXTCHANGE *)
	{
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::RequestSupportedAttrs(DWORD, ULONG, const TS_ATTRID *)
	{
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::RequestAttrsAtPosition(LONG, ULONG, const TS_ATTRID *, DWORD)
	{
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::RequestAttrsTransitioningAtPosition(LONG, ULONG, const TS_ATTRID *, DWORD)
	{
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::FindNextAttrTransition(LONG, LONG, ULONG, const TS_ATTRID *, DWORD, LONG *, BOOL *, LONG *)
	{
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::RetrieveRequestedAttrs(ULONG, TS_ATTRVAL *, ULONG *)
	{
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::GetEndACP(LONG *pacp)
	{
		if (!pacp)
		{
			return E_POINTER;
		}
		if (_lock == NONE)
		{
			return TS_E_NOLOCK;
		}
		*pacp = static_cast<LONG>(DocPositionToAcp(pdoc->Length()));
		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::GetActiveView(TsViewCookie *pvcView)
	{
		if (_lock == NONE)
		{
			return TS_E_NOLOCK;
		}
		if (!pvcView)
		{
			return E_INVALIDARG;
		}
		else
		{
			*pvcView = 0; // only one view
		}
		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::GetACPFromPoint(TsViewCookie /*vcView*/, const POINT */*ptScreen*/, DWORD /*dwFlags*/, LONG */*pacp*/)
	{
		// The legacy desktop TSF point-query interface is not implemented by
		// this UWP backend. CoreText layout requests and UIA use XAML transforms.
		return E_NOTIMPL;
	}

	IFACEMETHODIMP ScintillaWinUI::GetTextExt(TsViewCookie vcView, LONG acpStart, LONG acpEnd, RECT *prc, BOOL *pfClipped)
	{
		if (vcView != 0 || prc == 0 || pfClipped == 0)
		{
			return E_INVALIDARG;
		}
		if (_lock == NONE)
		{
			return TS_E_NOLOCK;
		}

		*prc = {};
		*pfClipped = FALSE;
		if (acpStart < 0 || acpEnd < acpStart || acpEnd > DocPositionToAcp(pdoc->Length()))
			return TS_E_INVALIDPOS;
		try {
			bool clipped = false;
			const auto rectangles = AutomationRangeRectangles(AcpToDocPosition(acpStart), AcpToDocPosition(acpEnd), &clipped);
			*pfClipped = clipped;
			if (rectangles.empty()) return TS_E_NOLAYOUT;
			// TSF accepts a single enclosing box; UIA exposes each visual island.
			auto bounds = rectangles.front();
			for (const auto &rectangle : rectangles) {
				bounds.left = std::min(bounds.left, rectangle.left);
				bounds.top = std::min(bounds.top, rectangle.top);
				bounds.right = std::max(bounds.right, rectangle.right);
				bounds.bottom = std::max(bounds.bottom, rectangle.bottom);
			}
			if (!_mainWrapper->TransformToScreen(bounds)) return TS_E_NOLAYOUT;
			if (!TextStoreConversions::EnclosingRect(bounds.left, bounds.top, bounds.right, bounds.bottom, *prc)) return TS_E_NOLAYOUT;
			return S_OK;
		} catch (...) {
			return winrt::to_hresult();
		}
	}

	IFACEMETHODIMP ScintillaWinUI::GetScreenExt(TsViewCookie vcView, RECT *prc)
	{
		if (vcView != 0 || prc == 0)
		{
			return E_INVALIDARG;
		}
		if (_lock == NONE)
		{
			return TS_E_NOLOCK;
		}

		*prc = {};
		auto pr{ GetTextRectangle() };
		if (!_mainWrapper->TransformToScreen(pr)) return TS_E_NOLAYOUT;
		if (!TextStoreConversions::EnclosingRect(pr.left, pr.top, pr.right, pr.bottom, *prc)) return TS_E_NOLAYOUT;

		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::OnEndComposition(ITfCompositionView */*pComposition*/)
	{
		if (_compositionCount) --_compositionCount;
		if (!_compositionCount) CompleteCoreTextComposition();
#ifdef EnableTsfDebugMessages
		DebugOut(L"OnEndComposition\n");
#endif
		//ImeEndComposition(); // Todo: Maybe
		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::OnStartComposition(ITfCompositionView */*pComposition*/, BOOL *pfOk)
	{
		++_compositionCount;
#ifdef EnableTsfDebugMessages
		DebugOut(L"OnStartComposition\n");
#endif
		if (pfOk)
		{
			*pfOk = TRUE;
		}
		//view.imeCaretBlockOverride = true;
		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::OnUpdateComposition(ITfCompositionView */*pComposition*/, ITfRange */*pRangeNew*/)
	{
#ifdef EnableTsfDebugMessages
		DebugOut(L"OnUpdateComposition\n");
#endif
		return S_OK;
	}

	Sci::Position ScintillaWinUI::AcpToDocPosition(Sci::Position acp, bool *acpWithinSurrogatePair)
	{
		const Sci::Line line{ pdoc->LineFromPositionIndex(acp, Scintilla::LineCharacterIndexType::Utf16) };
		Sci::Position c{ pdoc->IndexLineStart(line, Scintilla::LineCharacterIndexType::Utf16) };
		Sci::Position p{ pdoc->LineStart(line) };

		while (c < acp)
		{
			Sci::Position lp{ p };
			p = pdoc->NextPosition(p, 1);
			if (p - lp > 3)
			{
				c++;
			}
			c++;
		}

		if (acpWithinSurrogatePair)
		{
			*acpWithinSurrogatePair = c != acp;
		}

		return p;
	}

	Sci::Position ScintillaWinUI::DocPositionToAcp(Sci::Position docPosition)
	{
		// The maintained UTF-16 index includes the end sentinel. Range validation
		// must not rescan a potentially huge final line on every IME keystroke.
		if (docPosition == pdoc->Length() && IsUnicodeMode() &&
			FlagSet(pdoc->LineCharacterIndex(), Scintilla::LineCharacterIndexType::Utf16))
			return pdoc->IndexLineStart(pdoc->LinesTotal(), Scintilla::LineCharacterIndexType::Utf16);
		const auto line{ pdoc->LineFromPosition(docPosition) };
		return pdoc->CountUTF16(pdoc->LineStart(line), docPosition) + pdoc->IndexLineStart(pdoc->LineFromPosition(docPosition), Scintilla::LineCharacterIndexType::Utf16);
	}

	winrt::DUX::DispatcherTimer ScintillaWinUI::GetTimerForReason(TickReason reason)
	{
		switch (reason)
		{
		case TickReason::caret:
			return _caretTimer;
		case TickReason::scroll:
			return _scrollTimer;
		case TickReason::widen:
			return _widenTimer;
		case TickReason::dwell:
			return _dwellTimer;
		default:
			return nullptr; // Todo: throw exception
		}
	}

	bool ScintillaWinUI::FineTickerRunning(TickReason reason)
	{
		return GetTimerForReason(reason).IsEnabled();
	}

	void ScintillaWinUI::FineTickerStart(TickReason reason, int millis, int /*tolerance*/)
	{
		auto dispatcherTimer{ GetTimerForReason(reason) };
		dispatcherTimer.Interval(winrt::Windows::Foundation::TimeSpan{ std::chrono::milliseconds{ millis } });
		dispatcherTimer.Start();
	}

	void ScintillaWinUI::FineTickerCancel(TickReason reason)
	{
		GetTimerForReason(reason).Stop();
	}

	void ScintillaWinUI::ScrollText(Sci::Line /* linesToMove */) {
		//Platform::DebugPrintf("ScintillaWin::ScrollText %d\n", linesToMove);
		//::ScrollWindow(MainHWND(), 0,
		//	vs.lineHeight * linesToMove, 0, 0);
		//::UpdateWindow(MainHWND());
		Redraw();
		UpdateSystemCaret();
	}

	void ScintillaWinUI::SetVerticalScrollPos() {
		Editor::SetVerticalScrollPos();
		ChangeScrollPos(SB_VERT, topLine + verticalOffset / ScrollGeometry().RowHeight());
	}

	void ScintillaWinUI::SetHorizontalScrollPos() {
		if (!_applyingHorizontalViewport) CaptureHorizontalViewport();
		ChangeScrollPos(SB_HORZ, xOffset);
	}

	void ScintillaWinUI::HorizontalScrollToClamped(int xPos) {
		const HorizontalScrollRange range = GetHorizontalScrollRange();
		HorizontalScrollTo(std::clamp(xPos, 0, range.documentWidth - range.pageWidth + 1));
	}

	HorizontalScrollRange ScintillaWinUI::GetHorizontalScrollRange() const {
		const PRectangle rcText = GetTextRectangle();
		int pageWidth = static_cast<int>(rcText.Width());
		const int horizEndPreferred = std::max({ scrollWidth, pageWidth - 1, 0 });
		if (!horizontalScrollBarVisible || Wrapping())
			pageWidth = horizEndPreferred + 1;
		return { pageWidth, horizEndPreferred };
	}

	double ScintillaWinUI::HorizontalRightOrigin() const {
		return std::max(0.0, static_cast<double>(BidiLayoutWidth() - GetTextRectangle().Width()));
	}

	int ScintillaWinUI::ProjectHorizontalOffset(double leadingOffset) const {
		const double pixels = leadingOffset * (_mainWrapper->LogicalDpi() / 96.0);
		const double desired = BidirectionalR2L() ? HorizontalRightOrigin() - pixels : pixels;
		const auto range = GetHorizontalScrollRange();
		return static_cast<int>(std::clamp(std::round(desired), 0.0,
			static_cast<double>(std::max(0, range.documentWidth - range.pageWidth + 1))));
	}

	void ScintillaWinUI::CaptureHorizontalViewport() {
		if (_viewportRestore || _displayViewport || !BidirectionalR2L() || Wrapping())
			return;
		if (bidiWidthsInvalid) {
			// Input can arrive between metric invalidation and measurement. Its
			// pixels still refer to the last displayed origin and DPI scale.
			if (_horizontalViewport) _horizontalViewport->appliedX = xOffset;
			return;
		}
		_horizontalViewport = { HorizontalRightOrigin(), _mainWrapper->LogicalDpi() / 96.0, xOffset };
	}

	void ScintillaWinUI::ReconcileHorizontalViewport() {
		if (_applyingHorizontalViewport || _viewportRestore || _displayViewport ||
			!BidirectionalR2L() || Wrapping() || bidiWidthsInvalid || GetTextRectangle().Empty()) return;
		if (!_horizontalViewport) {
			CaptureHorizontalViewport();
		}
		const auto previous = *_horizontalViewport;
		if (previous.rightOrigin == HorizontalRightOrigin() &&
			previous.scale == _mainWrapper->LogicalDpi() / 96.0 &&
			previous.appliedX == xOffset &&
			pendingWidthMeasure == WidthMeasure::none) return;
		_applyingHorizontalViewport = true;
		struct Reset { bool &flag; ~Reset() { flag = false; } } reset{_applyingHorizontalViewport};
		// Publish the measured extent before moving the thumb. Neither automatic
		// range clamps nor this projection are new horizontal scrolling intent.
		if (trackLineWidth) {
			const int measured = std::max({bidiContentWidth, view.lineWidthMaxSeen, 1});
			scrollWidth = pendingWidthMeasure == WidthMeasure::none ? std::max(scrollWidth, measured) : measured;
		}
		pendingWidthMeasure = WidthMeasure::none;
		SetScrollBars();
		HorizontalScrollTo(ProjectHorizontalOffset(previous.LeadingOffset()));
		CaptureHorizontalViewport();
	}

	void ScintillaWinUI::UpdateScrollBarLayout()
	{
		// The fixed margins do not scroll. Keep the scrollbar under the text
		// rather than under the gutter, with pixel-to-DIP conversion in XAML.
		int marginWidth = 0;
		for (const MarginStyle &margin : vs.ms)
			marginWidth += margin.width;
		_mainWrapper->UpdateScrollBarLayout(marginWidth, vs.MarginsOnRight(BidirectionalR2L()));
	}

	bool ScintillaWinUI::ModifyScrollBars(Sci::Line nMax, Sci::Line nPage) {
		/*if (!IsVisible()) {
			return false;
		}*/

		bool modified = false;
		UpdateScrollBarLayout();
		(void)nMax;
		(void)nPage;
		if (_mainWrapper->HasScrollBars()) {
			const auto geometry = ScrollGeometry();
			const auto maximum = geometry.Maximum();
			const double end = verticalScrollBarVisible ? maximum.row + maximum.offset / geometry.RowHeight() : 0;
			const double page = std::max(0.0, GetTextRectangle().Height() / vs.lineHeight);
			if (_mainWrapper->VerticalScrollBarMaximum() != end || _mainWrapper->VerticalScrollBarViewportSize() != page ||
				_mainWrapper->VerticalScrollBarMinimum() != 0) {
				_mainWrapper->VerticalScrollBarViewportSize(page);
				_mainWrapper->VerticalScrollBarMinimum(0);
				_mainWrapper->VerticalScrollBarMaximum(end);
				// RangeBase retains an unclamped Value even while its getter is zero.
				// Publish the model with the new range, including when it collapses,
				// so a later expansion cannot resurrect an obsolete thumb position.
				_mainWrapper->VerticalScrollBarValue(std::clamp(
					topLine + verticalOffset / geometry.RowHeight(), 0.0, end));
				_mainWrapper->VerticalScrollBarVisible(end > 0);
				modified = true;
			}
		}
		const HorizontalScrollRange range = GetHorizontalScrollRange();
		if (ChangeHorizontalScrollRange(0, range.documentWidth, range.pageWidth)) {
			modified = true;
			if (scrollWidth < range.pageWidth && !_horizontalViewport) {
				HorizontalScrollTo(0);
			}
		}

		return modified;
	}

	void ScintillaWinUI::SetScrollBars()
	{
		if (!_displayViewport) {
			if (_applyingHorizontalViewport) { __super::SetScrollBars(); return; }
			// SetXYScroll can change X before publishing its larger range.
			// Adopt that intentional movement before suppressing automatic clamps.
			if (_horizontalViewport && xOffset != _horizontalViewport->appliedX)
				CaptureHorizontalViewport();
			{
				_applyingHorizontalViewport = true;
				struct Reset { bool &flag; ~Reset() { flag = false; } } reset{_applyingHorizontalViewport};
				__super::SetScrollBars();
			}
			ReconcileHorizontalViewport();
			return;
		}
		// Layout may clamp either axis. Retain the logical request through
		// ChangeScrollBars, including its vertical clamp after ModifyScrollBars.
		const auto revision = _displayViewportRevision;
		const auto row = DisplayFirstVisibleRow();
		const auto offset = DisplayHorizontalOffset();
		const auto vertical = DisplayVerticalOffset();
		__super::SetScrollBars();
		if (_displayViewport && revision == _displayViewportRevision) {
			_displayViewport->row = row;
			_displayViewport->leadingOffset = offset;
			_displayViewport->verticalOffset = vertical;
			_displayViewport->appliedTop = topLine;
			_displayViewport->appliedOffset = verticalOffset;
			_displayViewport->appliedX = xOffset;
		}
	}

	bool ScintillaWinUI::ChangeHorizontalScrollRange(int nMin, int nMax, UINT nPage) noexcept {
		if (!_mainWrapper->HasScrollBars())
		{
			return false;
		}

		const auto max{ std::max(0, nMax - static_cast<int>(nPage) + 1) };

		// ViewportSize must be set first or this causes an issue where the bars are the wrong length after a window resize

		if (static_cast<int>(_mainWrapper->HorizontalScrollBarMinimum()) != nMin ||
			static_cast<int>(_mainWrapper->HorizontalScrollBarMaximum()) != max ||
			static_cast<UINT>(_mainWrapper->HorizontalScrollBarViewportSize()) != nPage)
		{
			_mainWrapper->HorizontalScrollBarViewportSize(nPage);
			_mainWrapper->HorizontalScrollBarMinimum(nMin);
			_mainWrapper->HorizontalScrollBarMaximum(max);
			// Synchronize the retained Value as well as RangeBase's coerced value.
			_mainWrapper->HorizontalScrollBarValue(std::clamp<double>(xOffset, nMin, max));
			_mainWrapper->HorizontalScrollBarVisible(max != 0);
			return true;
		}
		return false;
	}

	// Change the scroll position but avoid repaint if changing to same value
	void ScintillaWinUI::ChangeScrollPos(int barType, double pos) {
		// Text can be populated before XAML creates the template's scroll bars.
		// Layout synchronizes their position once the bars exist.
		if (!_mainWrapper->HasScrollBars()) {
			return;
		}

		const auto value{ barType == SB_HORZ ? _mainWrapper->HorizontalScrollBarValue() : _mainWrapper->VerticalScrollBarValue() };
		if (value != pos) {
			DwellEnd(true);
			if (barType == SB_HORZ)
			{
				_mainWrapper->HorizontalScrollBarValue(pos);
			}
			else
			{
				_mainWrapper->VerticalScrollBarValue(pos);
			}
		}
	}

	namespace {

		constexpr unsigned int safeFoldingSize = 20;
		constexpr int highByteFirst = 0x80;
		constexpr int highByteLast = 0xFF;
		constexpr int minTrailByte = 0x30;

		// CreateFoldMap creates a fold map by calling platform APIs so will differ between platforms.
		void CreateFoldMap(int codePage, FoldMap *foldingMap) {
			for (unsigned char byte1 = highByteLast; byte1 >= highByteFirst; byte1--) {
				const char ch1 = byte1;
				if (DBCSIsLeadByte(codePage, ch1)) {
					for (unsigned char byte2 = highByteLast; byte2 >= minTrailByte; byte2--) {
						const char ch2 = byte2;
						const DBCSPair pair{ ch1, ch2 };
						const uint16_t index = DBCSIndex(ch1, ch2);
						(*foldingMap)[index] = pair;
						if (DBCSIsTrailByte(codePage, ch2)) {
							const std::string_view svBytes(pair.chars, 2);
							const int lenUni = WideCharLenFromMultiByte(codePage, svBytes);
							if (lenUni == 1) {
								// DBCS pair must produce a single Unicode BMP code point
								wchar_t codePoint = 0;
								WideCharFromMultiByte(codePage, svBytes, &codePoint, 1);
								if (codePoint) {
									// Could create a DBCS -> Unicode conversion map here
									const char *foldedUTF8 = CaseConvert(codePoint, CaseConversion::fold);
									if (foldedUTF8) {
										wchar_t wFolded[safeFoldingSize]{};
										const size_t charsConverted = UTF16FromUTF8(foldedUTF8, wFolded, std::size(wFolded));
										char back[safeFoldingSize]{};
										const int lengthBack = MultiByteFromWideChar(codePage, std::wstring(wFolded, charsConverted),
											back, std::size(back));
										if (lengthBack == 2) {
											// Only allow cases where input length and folded length are both 2
											(*foldingMap)[index] = { back[0], back[1] };
										}
									}
								}
							}
						}
					}
				}
			}
		}

		class CaseFolderDBCS : public CaseFolderTable {
			// Allocate the expandable storage here so that it does not need to be reallocated
			// for each call to Fold.
			const FoldMap *foldingMap = nullptr;
			UINT cp = 0;
		public:
			explicit CaseFolderDBCS(UINT cp_) : cp(cp_) {
				foldingMap = DBCSGetFoldMap(cp);
				if (!foldingMap) {
					FoldMap *pfm = DBCSCreateFoldMap(cp);
					CreateFoldMap(cp, pfm);
					foldingMap = pfm;
				}
			}
			size_t Fold(char *folded, size_t sizeFolded, const char *mixed, size_t lenMixed) override;
		};

		size_t CaseFolderDBCS::Fold(char *folded, [[maybe_unused]] size_t sizeFolded, const char *mixed, size_t lenMixed) {
			// This loop outputs the same length as input as for each char 1-byte -> 1-byte; 2-byte -> 2-byte
			assert(lenMixed <= sizeFolded);
			size_t lenOut = 0;
			for (size_t i = 0; i < lenMixed; i++) {
				const char ch = mixed[i];
				if (((i + 1) < lenMixed) && DBCSIsLeadByte(cp, ch)) {
					i++;
					const char ch2 = mixed[i];
					const uint16_t ind = DBCSIndex(ch, ch2);
					const char *pair = foldingMap->at(ind).chars;
					assert(pair[0]);
					assert(pair[1]);
					folded[lenOut++] = pair[0];
					folded[lenOut++] = pair[1];
				} else {
					const unsigned char uch = ch;
					folded[lenOut++] = mapping[uch];
				}
			}
			assert(lenOut == lenMixed);
			return lenOut;
		}

	}

	std::unique_ptr<CaseFolder> ScintillaWinUI::CaseFolderForEncoding() {
		const UINT cpDest = CodePageOfDocument();
		if (cpDest == CpUtf8) {
			return std::make_unique<CaseFolderUnicode>();
		}
		if (pdoc->dbcsCodePage) {
			return std::make_unique<CaseFolderDBCS>(cpDest);
		}
		std::unique_ptr<CaseFolderTable> pcf = std::make_unique<CaseFolderTable>();
		// Only for single byte encodings
		for (int i=highByteFirst; i<=highByteLast; i++) {
			char sCharacter[2] = "A";
			sCharacter[0] = static_cast<char>(i);
			wchar_t wCharacter[safeFoldingSize];
			const unsigned int lengthUTF16 = WideCharFromMultiByte(cpDest, sCharacter,
				wCharacter, std::size(wCharacter));
			if (lengthUTF16 == 1) {
				const char *caseFolded = CaseConvert(wCharacter[0], CaseConversion::fold);
				if (caseFolded) {
					wchar_t wLower[safeFoldingSize];
					const size_t charsConverted = UTF16FromUTF8(std::string_view(caseFolded),
						wLower, std::size(wLower));
					if (charsConverted == 1) {
						char sCharacterLowered[safeFoldingSize];
						const unsigned int lengthConverted = MultiByteFromWideChar(cpDest,
							std::wstring_view(wLower, charsConverted),
							sCharacterLowered, std::size(sCharacterLowered));
						if ((lengthConverted == 1) && (sCharacter[0] != sCharacterLowered[0])) {
							pcf->SetTranslation(sCharacter[0], sCharacterLowered[0]);
						}
					}
				}
			}
		}
		return pcf;
	}

	std::string ScintillaWinUI::CaseMapString(const std::string &s, CaseMapping caseMapping) {
		if (s.empty() || (caseMapping == CaseMapping::same))
			return s;

		const UINT cpDoc = CodePageOfDocument();
		if (cpDoc == CpUtf8) {
			return CaseConvertString(s, (caseMapping == CaseMapping::upper) ? CaseConversion::upper : CaseConversion::lower);
		}

		// Change text to UTF-16
		const std::wstring wsText = StringDecode(s, cpDoc);

		const DWORD mapFlags = LCMAP_LINGUISTIC_CASING |
			((caseMapping == CaseMapping::upper) ? LCMAP_UPPERCASE : LCMAP_LOWERCASE);

		// Change case
		const std::wstring wsConverted = StringMapCase(wsText, mapFlags);

		// Change back to document encoding
		std::string sConverted = StringEncode(wsConverted, cpDoc);

		return sConverted;
	}

	void ScintillaWinUI::Copy()
	{
		if (!sel.Empty())
		{
			SelectionText selectedText;
			CopySelectionRange(&selectedText);
			CopyToClipboard(selectedText);
		}
	}

	void ScintillaWinUI::Paste()
	{
		PasteAsync();
	}

	winrt::fire_and_forget ScintillaWinUI::PasteAsync()
	{
		auto lifetime{ get_strong() };
		// Todo: Editor needs to restore selection if undo is pressed (not limited to paste)

		// WinUI Todo: needs to recognize other paste shapes, formats, etc.

		winrt::hstring paste{};
		try
		{
			auto dpv{ winrt::Windows::ApplicationModel::DataTransfer::Clipboard::GetContent() };
			if (dpv.Contains(winrt::Windows::ApplicationModel::DataTransfer::StandardDataFormats::Text()))
			{
				paste = co_await dpv.GetTextAsync();
			}
		}
		catch (winrt::hresult_error const &)
		{
			co_return;
		}

		PasteText(std::wstring_view(paste));
	}

	ScintillaWinUI::~ScintillaWinUI()
	{
		StopJournals();
		// Each attached control holds its own index reference, independently
		// of temporary loaders or other controls sharing the document.
		pdoc->ReleaseLineCharacterIndex(LineCharacterIndexType::Utf16);
	}

	void ScintillaWinUI::PasteText(std::wstring_view text)
	{
		if (pdoc->IsReadOnly())
			return;
		auto str{ EncodeWString(text) };
		UndoGroup ug(pdoc);
		if (!ClearSelection(multiPasteMode == MultiPaste::Each)) return;

		const auto initialSel{ sel.RangeMain() }; // Intentional copy

		InsertPasteShape(str, PasteShape::stream);

		if (multiPasteMode == MultiPaste::Each && !(initialSel == sel.RangeMain())) // No != override
		{
			ClaimSelection();
		}

		Redraw();

		// The below is normally called immediately after paste, but it is duplicated here so it can happen after the async paste
		if ((caretSticky == CaretSticky::Off) || (caretSticky == CaretSticky::WhiteSpace))
		{
			SetLastXChosen();
		}
		EnsureCaretVisible();
	}

	void ScintillaWinUI::ClaimSelection()
	{
		if (_idleFinalized) return;
		// TSF already knows the selection it is setting. Echoing that change
		// during TextUpdating can invalidate the next queued keyboard update.
		if (_lock != NONE) return;
		// Windows does not have a primary selection
		if (_tsfCore)
		{
			_editContext.NotifySelectionChanged(winrt::Windows::UI::Text::Core::CoreTextRange{ static_cast<int32_t>(DocPositionToAcp(SelectionStart().Position())), static_cast<int32_t>(DocPositionToAcp(SelectionEnd().Position())) });
		}
		else
		{
			//TSF:  The selection has changed - notify the sink, if there's no lock held.
			if (_tfTextStoreACPSink && _lock == NONE)
			{
#ifdef EnableTsfDebugMessages
				DebugOut(L"OnSelectionChange\n");
#endif
				_tfTextStoreACPSink->OnSelectionChange();
			}
		}
	}

	void ScintillaWinUI::NotifyChange()
	{
		SendMessage(WM_COMMAND,
			MAKEWPARAM(GetCtrlID(), FocusChange::Change),
			reinterpret_cast<LPARAM>(nullptr));
	}

	void ScintillaWinUI::NotifyFocus(bool focus)
	{
		if (_idleFinalized) return;
		// Todo: notifyq
		// NOTE: Removed feature
		/*if (commandEvents)
		{
			SendMessage(WM_COMMAND,
				MAKEWPARAM(GetCtrlID(), focus ? FocusChange::Setfocus : FocusChange::Killfocus),
				reinterpret_cast<LPARAM>(nullptr));
		}*/
		if (_tsfCore)
		{
			if (focus) // Todo: should this be inside if (commandEvents)?
			{
				_editContext.NotifyFocusEnter();
			}
			else
			{
				_editContext.NotifyFocusLeave();
			}
		}
		else if (_tfThreadManager)
		{
			winrt::check_hresult(_tfThreadManager->SetFocus(focus ? _tfDocumentManager.get() : nullptr));
		}
		// Retire stale composition state after TSF has processed focus loss,
		// even if it did not send an end-composition notification.
		if (!focus)
		{
			_compositionCount = 0;
			CompleteCoreTextComposition();
		}
		Editor::NotifyFocus(focus);
	}

	void ScintillaWinUI::NotifyParent(Scintilla::NotificationData scn)
	{
		if (_lock != NONE)
		{
			// Todo: notification queue might defeat the point of "before" notifications
			notifyq.push(std::make_unique<NotifyMessage>(static_cast<uptr_t>(GetCtrlID()), scn, _fromNotifyQueue, _deletedUtf16Length));
		}
		else
		{
			ProcessNotifyMessage(static_cast<uptr_t>(GetCtrlID()), scn, _shouldNotifyTsf, _deletedUtf16Length);
		}
		// Todo: Probably do not need GetCtrlID
	}

	void ScintillaWinUI::CopyToClipboard(const SelectionText &selectedText)
	{
		// WinUI Todo: This could be a lot more complicated
		// Also, you could copy the win32 version if the winrt version can't do some of those things
		winrt::Windows::ApplicationModel::DataTransfer::DataPackage dp{};
		// Todo: RequestedOperation = DataPackageOperation::Move (cut)/Copy
		dp.SetText(winrt::to_hstring(std::string_view(selectedText.Data(), selectedText.Length())));
		try
		{
			winrt::Windows::ApplicationModel::DataTransfer::Clipboard::SetContent(dp);
			winrt::Windows::ApplicationModel::DataTransfer::Clipboard::Flush();
		}
		catch (winrt::hresult_error const &)
		{
			// Todo: Retry
		}
	}

	void ScintillaWinUI::SetMouseCapture(bool on)
	{
		_mainWrapper->SetMouseCapture(on);
	}

	bool ScintillaWinUI::HaveMouseCapture()
	{
		return _mainWrapper->HaveMouseCapture();
	}

	bool ScintillaWinUI::ValidCodePage(int codePage) const
	{
		return codePage == 0 || codePage == CpUtf8 || IsDBCSCodePage(codePage);
	}

	std::string ScintillaWinUI::UTF8FromEncoded(std::string_view encoded) const
	{
		if (IsUnicodeMode()) {
			return std::string(encoded);
		}
		// Pivot through wide string
		std::wstring ws = StringDecode(encoded, CodePageOfDocument());
		return StringEncode(ws, CpUtf8);
	}

	std::string ScintillaWinUI::EncodedFromUTF8(std::string_view utf8) const
	{
		if (IsUnicodeMode()) {
			return std::string(utf8);
		}
		// Pivot through wide string
		std::wstring ws = StringDecode(utf8, CpUtf8);
		return StringEncode(ws, CodePageOfDocument());
	}

	Scintilla::sptr_t ScintillaWinUI::DefWndProc(Scintilla::Message /*iMessage*/, Scintilla::uptr_t /*wParam*/, Scintilla::sptr_t /*lParam*/)
	{
		return 0;
	}

	void ScintillaWinUI::SetCallTipHoverColor(ColourRGBA color)
	{
		ct.colourHovered = color;
	}

	void ScintillaWinUI::SetCallTipBackgroundColorTransparent(ColourRGBA color)
	{
		ct.colourBG = color;
	}

	void ScintillaWinUI::CreateCallTipWindow(PRectangle rc)
	{
		if (!ct.wCallTip.Created())
		{
			ct.wCallTip = static_cast<WinUIEditor::Wrapper *>(_mainWrapper->CreateCallTipWindow(rc, get_strong()).get());
			//ct.wDraw = ...; // Todo: decide if wDraw is needed and/or harmful
		}
	}

	void ScintillaWinUI::AddToPopUp(const char */*label*/, int /*cmd*/, bool /*enabled*/)
	{
	}

	void ScintillaWinUI::DpiChanged()
	{
		CancelSmoothScroll();
		const double scale = _mainWrapper->LogicalDpi() / 96.0;
		// The preferred column is stored in device pixels. Preserve its DIP
		// distance on first attachment and when moving between display scales.
		if (lastXChosen) lastXChosen->offset *= scale / viewportScale;
		viewportScale = scale;
		_mainWrapper->AdjustCallTipPadding(ct);

		InvalidateStyleRedraw();
	}

	void ScintillaWinUI::SizeChanged()
	{
		CancelSmoothScroll();
		_layoutScrollBars = _mainWrapper->ScrollBarVisibility();
		ChangeSize();
		if (_viewportRestore) Redraw();
	}

	void ScintillaWinUI::FocusChanged(bool focused)
	{
		if (_idleFinalized) return;
		if (!focused) CancelSmoothScroll();
		SetFocusState(focused);
	}

	void ScintillaWinUI::PointerPressed(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers)
	{
		CancelSmoothScroll();
		if (_lock != NONE)
		{
			msgq.push(std::make_unique<PointerMessage>(PointerMessage::PointerEventType::PointerPressed, point, timestamp, modifiers));
		}
		else
		{
			ProcessPointerPressedMessage(point, timestamp, modifiers);
		}
	}

	void ScintillaWinUI::RightPointerPressed(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers)
	{
		CancelSmoothScroll();
		if (_lock != NONE)
		{
			msgq.push(std::make_unique<PointerMessage>(PointerMessage::PointerEventType::RightPointerPressed, point, timestamp, modifiers));
		}
		else
		{
			ProcessRightPointerPressedMessage(point, timestamp, modifiers);
		}
	}

	void ScintillaWinUI::PointerMoved(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers, winrt::DUI::PointerPoint const &pointerPoint)
	{
		//SetTrackMouseLeaveEvent(true); // WinUI Todo: fix this
		// Todo: might want to check if actually moved
		if (_lock != NONE)
		{
			msgq.push(std::make_unique<PointerMessage>(PointerMessage::PointerEventType::PointerMoved, point, timestamp, modifiers, pointerPoint));
		}
		else
		{
			ProcessPointerMovedMessage(point, timestamp, modifiers, pointerPoint);
		}
	}

	void ScintillaWinUI::PointerReleased(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers)
	{
		if (_lock != NONE)
		{
			msgq.push(std::make_unique<PointerMessage>(PointerMessage::PointerEventType::PointerReleased, point, timestamp, modifiers));
		}
		else
		{
			ProcessPointerReleasedMessage(point, timestamp, modifiers);
		}
	}

	void ScintillaWinUI::ProcessPointerPressedMessage(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers)
	{
		// Scintilla compares unsigned millisecond intervals across timer wrap.
		ButtonDownWithModifiers(Point{ point.X, point.Y }, static_cast<unsigned int>(timestamp), WindowsModifiers(modifiers));
	}

	void ScintillaWinUI::ProcessRightPointerPressedMessage(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers)
	{
		const Point pt{ point.X, point.Y };
		if (!PointInSelection(pt))
		{
			CancelModes();
			SetEmptySelection(SPositionFromLocation(pt, false, false, false));
		}

		RightButtonDownWithModifiers(pt, static_cast<unsigned int>(timestamp), WindowsModifiers(modifiers));
	}

	void ScintillaWinUI::ProcessPointerMovedMessage(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers, winrt::DUI::PointerPoint const &pointerPoint)
	{
		//SetTrackMouseLeaveEvent(true); // WinUI Todo: fix this
		// Todo: might want to check if actually moved
		if (inDragDrop == DragDrop::initial)
		{
			_dragPointer = pointerPoint;
		}
		ButtonMoveWithModifiers(Point{ point.X, point.Y }, static_cast<unsigned int>(timestamp), WindowsModifiers(modifiers));
	}

	void ScintillaWinUI::ProcessPointerReleasedMessage(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers)
	{
		ButtonUpWithModifiers(Point{ point.X, point.Y }, static_cast<unsigned int>(timestamp), WindowsModifiers(modifiers));
	}

	namespace {
		double ScrollTime() noexcept {
			return std::chrono::duration<double>(std::chrono::steady_clock::now().time_since_epoch()).count();
		}
	}

	void ScintillaWinUI::CancelSmoothScroll() noexcept
	{
		++_scrollAnimationRevision;
		_verticalScrollAnimation.Cancel();
		_horizontalScrollAnimation.Cancel();
		_scrollRenderingRevoker.revoke();
	}

	HorizontalScrollGeometry ScintillaWinUI::HorizontalGeometry() const
	{
		const auto range = GetHorizontalScrollRange();
		return {range.documentWidth - range.pageWidth + 1, viewportScale, BidirectionalR2L(), HorizontalRightOrigin()};
	}

	void ScintillaWinUI::ScrollBy(double horizontalDelta, double verticalDelta, bool animated)
	{
		if (!std::isfinite(horizontalDelta) || !std::isfinite(verticalDelta)) throw winrt::hresult_invalid_argument();
		if (_idleFinalized) return;
		if (Wrapping()) horizontalDelta = 0;
		if (horizontalDelta == 0 && verticalDelta == 0) return;
		if (!BeginScrollInteraction(horizontalDelta != 0, verticalDelta != 0)) return;
		const auto revision = ++_scrollAnimationRevision;
		RefreshStyleData();
		if (horizontalDelta != 0) PrepareBidiCanvas();
		if (revision != _scrollAnimationRevision) return;
		if (animated && !_idleSuspended && _mainWrapper->Height() > 0) {
			if (!_scrollSettings) _scrollSettings = winrt::Windows::UI::ViewManagement::UISettings{};
			animated = _scrollSettings.AnimationsEnabled();
		} else {
			animated = false;
		}
		const auto now = ScrollTime();
		if (verticalDelta != 0 || !animated)
			_verticalScrollAnimation.Retarget(ScrollGeometry(), {topLine, verticalOffset}, verticalDelta, now, animated);
		if (horizontalDelta != 0 || !animated) {
			const auto horizontal = HorizontalGeometry();
			_horizontalScrollAnimation.Retarget(horizontal, horizontal.FromPixels(xOffset),
				BidirectionalR2L() ? -horizontalDelta : horizontalDelta, now, animated);
		}
		if (!animated) { AdvanceSmoothScroll(true); return; }
		if (!IsScrollAnimating()) { _scrollRenderingRevoker.revoke(); return; }
		if (!_scrollRenderingRevoker) {
			_scrollRenderingRevoker = winrt::DUX::Media::CompositionTarget::Rendering(winrt::auto_revoke,
				[weak = get_weak()](auto const &, auto const &) {
					if (auto self = weak.get()) self->AdvanceSmoothScroll();
				});
		}
	}

	void ScintillaWinUI::AdvanceSmoothScroll(bool finish)
	{
		if (_idleFinalized || (_idleSuspended && !finish)) { CancelSmoothScroll(); return; }
		const auto revision = _scrollAnimationRevision;
		const auto geometry = ScrollGeometry();
		const bool animated = !finish && _scrollSettings && _scrollSettings.AnimationsEnabled();
		const auto now = ScrollTime();
		const auto position = animated ?
			_verticalScrollAnimation.Advance(geometry, {topLine, verticalOffset}, now, viewportScale) :
			_verticalScrollAnimation.Finish(geometry, {topLine, verticalOffset});
		ScrollToPosition(position);
		if (revision != _scrollAnimationRevision) return;
		// Vertical styling may grow the RTL canvas and reconcile its physical
		// origin. Resolve X afterwards, against the unchanged leading distance.
		const auto horizontalGeometry = HorizontalGeometry();
		const auto horizontal = animated ?
			_horizontalScrollAnimation.Advance(horizontalGeometry, horizontalGeometry.FromPixels(xOffset), now, viewportScale) :
			_horizontalScrollAnimation.Finish(horizontalGeometry, horizontalGeometry.FromPixels(xOffset));
		HorizontalScrollToClamped(horizontalGeometry.PixelOffset(horizontal));
		if (revision != _scrollAnimationRevision) return;
		NotifyUpdateUI();
		if (revision == _scrollAnimationRevision && !IsScrollAnimating()) _scrollRenderingRevoker.revoke();
	}

	void ScintillaWinUI::MarkSelectionFromScroll() noexcept
	{
		_scrollSelection = ScrollSelectionStamp{_documentAttachmentGeneration, _documentRevision, selectionRevision};
	}

	bool ScintillaWinUI::IsSelectionFromScroll() const noexcept
	{
		return _scrollSelection && _scrollSelection->attachment == _documentAttachmentGeneration &&
			_scrollSelection->document == _documentRevision && _scrollSelection->selection == selectionRevision;
	}

	void ScintillaWinUI::SelectionWritten(SelectionOrigin origin) noexcept
	{
		if (origin == SelectionOrigin::Scroll) MarkSelectionFromScroll();
		else _scrollSelection.reset();
	}

	bool ScintillaWinUI::BeginScrollInteraction(bool horizontal, bool vertical)
	{
		// Input owns the current selection before any reentrant observer runs.
		MarkSelectionFromScroll();
		const auto revision = _scrollAnimationRevision;
		_mainWrapper->NotifyScrollStarted();
		if (revision != _scrollAnimationRevision || _idleFinalized) return false;
		_viewportRestore.reset();
		if (_displayViewport) {
			// User input takes ownership from what was actually displayed, even
			// if an older peer request has not painted yet. Keep the other axis's
			// logical intent, including a deliberately clamped horizontal pan.
			const bool pending = _displayViewport->pending;
			if (horizontal) {
				_displayViewport->leadingOffset = std::max(0.0,
					(BidirectionalR2L() ? _displayViewport->rightOrigin - xOffset : xOffset) / _displayViewport->scale);
			}
			if (vertical) {
				_displayViewport->row = topLine;
				_displayViewport->verticalOffset = verticalOffset;
			}
			_displayViewport->pending = false;
			++_displayViewportRevision;
			if (pending) {
				ContainerNeedsUpdate(Update::VScroll | Update::HScroll);
				NotifyUpdateUI();
			}
		}
		return revision == _scrollAnimationRevision && !_idleFinalized;
	}

	void ScintillaWinUI::PointerWheelChanged(int delta, bool horizontal, winrt::Windows::System::VirtualKeyModifiers modifiers)
	{
		/*if (!mouseWheelCaptures) {
			// if the mouse wheel is not captured, test if the mouse
			// pointer is over the editor window and if not, don't
			// handle the message but pass it on.
			RECT rc;
			GetWindowRect(MainHWND(), &rc);
			const POINT pt = POINTFromLParam(lParam);
			if (!PtInRect(&rc, pt))
				return ::DefWindowProc(MainHWND(), iMessage, wParam, lParam);
		}
		// if autocomplete list active then send mousewheel message to it
		if (ac.Active()) {
			HWND hWnd = HwndFromWindow(*(ac.lb));
			::SendMessage(hWnd, iMessage, wParam, lParam);
			break;
		}*/

		// Treat Shift+WM_MOUSEWHEEL as horizontal scrolling, not data-zoom.
		if (horizontal || (static_cast<int>(modifiers) & static_cast<int>(winrt::Windows::System::VirtualKeyModifiers::Shift))) {
			const auto charsPerScroll = WinUIEditor::WheelScrollUnits(true);
			if (vs.wrap.state != Wrap::None || charsPerScroll == 0) {
				return;
			}
			// A character is much narrower than a line is tall. Give horizontal
			// wheel input a modest speed boost without changing vertical input,
			// the Windows character count, or page-at-a-time scrolling.
			constexpr double horizontalWheelGain = 2.0;
			const double widthPerStep = charsPerScroll == WHEEL_PAGESCROLL
				? GetTextRectangle().Width() : charsPerScroll * vs.aveCharWidth * horizontalWheelGain;
			ScrollBy(static_cast<double>(delta) / WHEEL_DELTA * widthPerStep * (horizontal ? 1 : -1) / viewportScale, 0, true);
			return;
		}

		// Zoom remains discrete; scrolling consumes every high-resolution delta.
		const auto linesPerScroll = WinUIEditor::WheelScrollUnits(false);
		if (linesPerScroll != 0) {
			Sci::Line linesToScroll = linesPerScroll;
			if (linesPerScroll == WHEEL_PAGESCROLL)
				linesToScroll = std::max<Sci::Line>(1, LinesOnScreen() - 1);
			if (linesToScroll == 0) {
				linesToScroll = 1;
			}
			if (static_cast<int>(modifiers) & static_cast<int>(winrt::Windows::System::VirtualKeyModifiers::Control)) {
				CancelSmoothScroll();
				if (!zoomWheelDelta.Accumulate(delta)) return;
				linesToScroll *= zoomWheelDelta.Actions();
				// Zoom! We play with the font sizes in the styles.
				// Number of steps/line is ignored, we just care if sizing up or down
				if (linesToScroll < 0) {
					KeyCommand(Message::ZoomIn);
				}
				else {
					KeyCommand(Message::ZoomOut);
				}
			}
			else {
				ScrollBy(0, -static_cast<double>(delta) / WHEEL_DELTA * linesToScroll * vs.lineHeight / viewportScale, true);
			}
		}
	}

	void ScintillaWinUI::PointerExited()
	{
		MouseLeave();
	}

	void ScintillaWinUI::HorizontalScroll(ScrollEventType event, int value) {
		CancelSmoothScroll();
		if (!BeginScrollInteraction(true, false)) return;
		int xPos = xOffset;
		const PRectangle rcText = GetTextRectangle();
		const int pageWidth = static_cast<int>(rcText.Width() * 2 / 3);
		constexpr int pixelsPerArrow = 20;
		switch (event) {
		case ScrollEventType::SmallDecrement:
			xPos -= pixelsPerArrow;
			break;
		case ScrollEventType::SmallIncrement:	// May move past the logical end
			xPos += pixelsPerArrow;
			break;
		case ScrollEventType::LargeDecrement:
			xPos -= pageWidth;
			break;
		case ScrollEventType::LargeIncrement:
			xPos += pageWidth;
			break;
		case ScrollEventType::First:
			xPos = 0;
			break;
		case ScrollEventType::Last:
			xPos = scrollWidth;
			break;
		case ScrollEventType::ThumbPosition:
		case ScrollEventType::ThumbTrack: {
			xPos = value;
		}
										break;
		}
		HorizontalScrollToClamped(xPos);
	}

	void ScintillaWinUI::Scroll(ScrollEventType event, double value) {
		CancelSmoothScroll();
		if (!BeginScrollInteraction()) return;
		//DWORD dwStart = timeGetTime();
		//Platform::DebugPrintf("Scroll %x %d\n", wParam, lParam);

		//Platform::DebugPrintf("ScrollInfo %d mask=%x min=%d max=%d page=%d pos=%d track=%d\n", b,sci.fMask,
		//sci.nMin, sci.nMax, sci.nPage, sci.nPos, sci.nTrackPos);
		const auto geometry = ScrollGeometry();
		auto position = VerticalScrollPosition{topLine, verticalOffset};
		switch (event) {
		case ScrollEventType::SmallDecrement:
			position.offset -= geometry.RowHeight();
			break;
		case ScrollEventType::SmallIncrement:
			position.offset += geometry.RowHeight();
			break;
		case ScrollEventType::LargeDecrement:
			position.offset -= LinesToScroll() * geometry.RowHeight(); break;
		case ScrollEventType::LargeIncrement: position.offset += LinesToScroll() * geometry.RowHeight(); break;
		case ScrollEventType::First: position = {}; break;
		case ScrollEventType::Last: position = geometry.Maximum(); break;
		case ScrollEventType::ThumbPosition:
		case ScrollEventType::ThumbTrack: {
			const auto maximum = geometry.Maximum();
			value = std::clamp(value, 0.0, maximum.row + maximum.offset / geometry.RowHeight());
			if (value >= static_cast<double>(maximum.row)) {
				position = {maximum.row, (value - maximum.row) * geometry.RowHeight()};
			} else {
				const auto row = static_cast<Sci::Line>(value);
				position = {row, (value - row) * geometry.RowHeight()};
			}
			break;
		}
		default: return;
		}
		ScrollToPosition(position);
		NotifyUpdateUI();
	}

	void ScintillaWinUI::KeyDown(winrt::Windows::System::VirtualKey key, winrt::Windows::System::VirtualKeyModifiers modifiers, bool const isExtendedKey, bool *handled)
	{
		if (_lock != NONE)
		{
			msgq.push(std::make_unique<KeyMessage>(KeyMessage::KeyEventType::KeyDown, key, modifiers, isExtendedKey));
		}
		else
		{
			ProcessKeyDownMessage(key, modifiers, isExtendedKey, handled);
		}
	}

	constexpr bool RECTContains(RECT rect, PRectangle rc) noexcept
	{
		return (rc.left >= rect.left) && (rc.right <= rect.right) &&
			(rc.top >= rect.top) && (rc.bottom <= rect.bottom);
	}

	IFACEMETHODIMP ScintillaWinUI::UpdatesNeeded()
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		::Notepads::Editor::Diagnostics::UiTrace::Scope trace{::Notepads::Editor::Diagnostics::UiTrace::Phase::UpdatesNeeded};
#endif
		try {
			if (_idleFinalized || !_mainWrapper->IsDrawingVisible()) return S_OK;
			// This callback consumes the prior coalesced invalidation even when
			// viewport preparation must wait before Editor::Paint can run.
			redrawPendingText = redrawPendingMargin = false;
			_textPrefetchInPaint = !std::exchange(_textPrefetchRequested, false);
			struct ResetPaintState {
				PaintState &state;
				bool &allText;
				bool &pendingText;
				bool &pendingMargin;
				~ResetPaintState() {
					state = PaintState::notPainting;
					allText = false;
					// Preparation can request another invalidation before returning
					// early. Keep future timer/edit repairs eligible to invalidate.
					pendingText = pendingMargin = false;
				}
			} reset{ paintState, paintingAllText, redrawPendingText, redrawPendingMargin };

			view.UpdateVisibleLineLayouts(*this, vs.lineHeight, GetTextRectangle());
			if (!PrepareViewportRestore()) return S_OK;
			// Prepare before collecting dirty tiles: a later wide row must repaint
			// untouched tiles containing shorter paragraphs at the previous edge.
			if (_displayViewport) {
				if (!PrepareDisplayViewport()) return S_OK;
			} else {
				PrepareBidiCanvas();
				if (BidirectionalR2L() && !Wrapping() &&
					(bidiWidthsInvalid || _mainWrapper->ScrollBarVisibility() != _layoutScrollBars)) return S_OK;
			}

			ULONG drawingBoundsCount = 0;
			winrt::check_hresult(_mainWrapper->VsisNative()->GetUpdateRectCount(&drawingBoundsCount));
			std::unique_ptr<RECT[]> drawingBounds{ std::make_unique<RECT[]>(drawingBoundsCount) };
			winrt::check_hresult(_mainWrapper->VsisNative()->GetUpdateRects(drawingBounds.get(), drawingBoundsCount));
			paintState = PaintState::painting;

			// Use the compositor's non-overlapping uniform tiles directly. Coalescing
			// them forces extra compositor copies and increases surface memory.
			for (ULONG i = 0; i < drawingBoundsCount; i++)
			{
				paintingAllText = RECTContains(drawingBounds[i], GetClientRectangle());
				DrawBit(drawingBounds[i]);

				if (paintState == PaintState::abandoned)
					break;
			}

			if (paintState == PaintState::abandoned)
			{
				// Styling or brace highlights need more area than the original tile.
				paintState = PaintState::painting;
				paintingAllText = true;
				DrawBit(RECT{ 0, 0, _mainWrapper->Width(), _mainWrapper->Height() });
			}
			return S_OK;
		} catch (...) {
			const HRESULT result = winrt::to_hresult();
			// Buffered line surfaces can still own clips from an interrupted paint.
			// Drop them after DrawBit has closed its local surface and both draws.
			DropGraphics();
			redrawPendingText = redrawPendingMargin = false;
			try { Redraw(); } catch (...) { /* Preserve the original paint failure. */ }
			return result;
		}
	}

	void ScintillaWinUI::RestoreViewport(double horizontalOffset, int64_t documentLine, int64_t subLine, double offset, bool preservePreferredColumn)
	{
		if (!std::isfinite(horizontalOffset) || horizontalOffset < 0 ||
			documentLine < -1 || subLine < 0 || !std::isfinite(offset) || offset < 0)
			throw winrt::hresult_invalid_argument();
		CancelSmoothScroll();
		_displayViewport.reset();
		_horizontalViewport.reset();
		_viewportRestore = { horizontalOffset, documentLine, subLine, offset };
		if (!preservePreferredColumn) lastXChosen.reset();
		Redraw();
	}

	double ScintillaWinUI::DisplayHorizontalOffset() const noexcept
	{
		if (!_displayViewport) {
			if (_viewportRestore) return _viewportRestore->horizontalOffset;
			if (Wrapping()) return 0;
			if (_horizontalViewport) return std::max(0.0, _horizontalViewport->LeadingOffset());
			// The RTL canvas depends on previously measured lines. Persist the
			// distance from its leading edge, without measuring more text here.
			const double offset = BidirectionalR2L() ?
				BidiLayoutWidth() - GetTextRectangle().Width() - xOffset : xOffset;
			return std::max(0.0, offset) / (_mainWrapper->LogicalDpi() / 96.0);
		}
		const auto &viewport = *_displayViewport;
		if (xOffset == viewport.appliedX) return viewport.leadingOffset;
		// A physical scroll is interpreted against the last displayed geometry,
		// not new metrics that have not yet been projected onto the viewport.
		return std::max(0.0, (BidirectionalR2L() ? viewport.rightOrigin - xOffset : xOffset) / viewport.scale);
	}

	int64_t ScintillaWinUI::DisplayFirstVisibleRow() const noexcept
	{
		return _displayViewport && topLine == _displayViewport->appliedTop && verticalOffset == _displayViewport->appliedOffset ? _displayViewport->row : topLine;
	}

	double ScintillaWinUI::DisplayVerticalOffset() const noexcept
	{
		if (_viewportRestore) return _viewportRestore->verticalOffset;
		return _displayViewport && topLine == _displayViewport->appliedTop && verticalOffset == _displayViewport->appliedOffset ?
			_displayViewport->verticalOffset : verticalOffset;
	}

	void ScintillaWinUI::SetVerticalViewport(int64_t row, double offset)
	{
		if (row < 0 || !std::isfinite(offset) || offset < 0) throw winrt::hresult_invalid_argument();
		CancelSmoothScroll();
		if (!BeginScrollInteraction()) return;
		RefreshStyleData();
		ScrollToPosition({static_cast<Sci::Line>(std::min<int64_t>(row, std::numeric_limits<Sci::Line>::max())), offset});
		NotifyUpdateUI();
	}

	void ScintillaWinUI::SetDisplayViewport(int64_t row, double leadingOffset, double offset)
	{
		if (row < 0 || !std::isfinite(leadingOffset) || leadingOffset < 0 || !std::isfinite(offset) || offset < 0 || Wrapping())
			throw winrt::hresult_invalid_argument();
		CancelSmoothScroll();
		if (_displayViewport && row == DisplayFirstVisibleRow() &&
			leadingOffset == DisplayHorizontalOffset() && offset == DisplayVerticalOffset()) return;
		_viewportRestore.reset();
		_horizontalViewport.reset();
		auto viewport = _displayViewport.value_or(DisplayViewport{});
		if (!_displayViewport) viewport.scale = _mainWrapper->LogicalDpi() / 96.0;
		viewport.row = row;
		viewport.leadingOffset = leadingOffset;
		viewport.verticalOffset = offset;
		viewport.appliedX = xOffset;
		viewport.appliedTop = topLine;
		viewport.appliedOffset = verticalOffset;
		viewport.pending = true;
		_displayViewport = viewport;
		++_displayViewportRevision;
		Redraw();
	}

	bool ScintillaWinUI::PrepareDisplayViewport()
	{
		if (_mainWrapper->ScrollBarVisibility() != _layoutScrollBars ||
			_mainWrapper->Width() <= 0 || _mainWrapper->Height() <= 0) return false;
		const auto revision = _displayViewportRevision;
		auto viewport = *_displayViewport;
		viewport.row = DisplayFirstVisibleRow();
		viewport.leadingOffset = DisplayHorizontalOffset();
		viewport.verticalOffset = DisplayVerticalOffset();
		viewport.appliedX = xOffset;
		viewport.appliedTop = topLine;
		viewport.appliedOffset = verticalOffset;
		_displayViewport = viewport;
		ResumeIdleWork();
		RefreshStyleData();
		WrapLines(WrapScope::wsVisible);
		if (!_displayViewport || revision != _displayViewportRevision) return false;
		const auto position = ScrollGeometry().Clamp({static_cast<Sci::Line>(std::min<int64_t>(viewport.row, MaxScrollPos())), viewport.verticalOffset});
		SetTopLine(position.row, position.offset);
		viewport.appliedTop = topLine;
		viewport.appliedOffset = verticalOffset;
		viewport.appliedX = xOffset;
		_displayViewport = viewport;
		scrollToAfterWrap.reset();
		PrepareBidiCanvas();
		bool waitForBackgroundWidth = false;
		if (trackLineWidth) {
			const int measured = BidirectionalR2L() ? std::max(bidiContentWidth, view.lineWidthMaxSeen) :
				MeasureVisibleLineWidth(true);
			if (measured < 0 || (BidirectionalR2L() && bidiWidthsInvalid)) return false;
			// A font/DPI change replaces old measurements; edits retain the
			// established extent. Clamp only when projecting below, after saving
			// the logical viewport, so this is never interpreted as scrolling.
			waitForBackgroundWidth = pendingWidthMeasure == WidthMeasure::metrics && view.HasPendingLeadingLayouts();
			if (waitForBackgroundWidth) {
				const double extent = std::ceil(viewport.leadingOffset * (_mainWrapper->LogicalDpi() / 96.0) +
					GetTextRectangle().Width());
				scrollWidth = std::max({scrollWidth, measured,
					static_cast<int>(std::clamp(extent, 1.0, static_cast<double>(INT_MAX)))});
			} else {
				scrollWidth = pendingWidthMeasure == WidthMeasure::metrics ?
					std::max({measured, view.lineWidthMaxSeen, 1}) : std::max(scrollWidth, measured);
			}
		}
		if (!waitForBackgroundWidth) pendingWidthMeasure = WidthMeasure::none;
		SetScrollBars();
		if (!_displayViewport || revision != _displayViewportRevision ||
			_mainWrapper->ScrollBarVisibility() != _layoutScrollBars) return false;
		const double scale = _mainWrapper->LogicalDpi() / 96.0;
		const double rightOrigin = std::max(0.0, static_cast<double>(BidiLayoutWidth() - GetTextRectangle().Width()));
		const int x = ProjectHorizontalOffset(viewport.leadingOffset);
		HorizontalScrollTo(x);
		SetVerticalScrollPos();
		if (!_displayViewport || revision != _displayViewportRevision) return false;
		// Even a fully clamped request has a new logical viewport for its peer.
		if (viewport.pending) ContainerNeedsUpdate(Update::VScroll | Update::HScroll);
		viewport.pending = false;
		viewport.appliedX = xOffset;
		viewport.appliedTop = topLine;
		viewport.appliedOffset = verticalOffset;
		viewport.rightOrigin = rightOrigin;
		viewport.scale = scale;
		_displayViewport = viewport;
		return true;
	}

	bool ScintillaWinUI::PrepareViewportRestore()
	{
		if (!_viewportRestore) return true;
		if (_mainWrapper->ScrollBarVisibility() != _layoutScrollBars) return false;
		if (_mainWrapper->Width() <= 0 || _mainWrapper->Height() <= 0) return false;
		// XAML can request pixels before Loaded. Wrapping must retain its idle
		// budget instead of falling back to a synchronous whole-document wrap.
		ResumeIdleWork();
		RefreshStyleData();
		const auto request = *_viewportRestore;
		const double scale = _mainWrapper->LogicalDpi() / 96.0;
		const auto line = request.documentLine < 0 ? pdoc->SciLineFromPosition(sel.MainCaret()) :
			static_cast<Sci::Line>(std::min<int64_t>(request.documentLine, pdoc->LinesTotal() - 1));
		auto subLine = static_cast<Sci::Line>(std::min<int64_t>(request.subLine, INT_MAX));
		if (Wrapping()) {
			// Prepare the anchor itself, even if very long preceding lines exhaust
			// the normal visible-wrap budget before reaching it.
			const auto text = GetTextRectangle();
			wrapWidth = static_cast<int>(text.Width());
			AutoSurface surface(this);
			if (!surface) return false;
			pdoc->EnsureStyledTo(pdoc->LineStart(line + 1));
			WrapOneLine(surface, line);
			if (request.documentLine < 0) {
				SetTopLine(pcs->DisplayFromDoc(line), 0);
				subLine = static_cast<Sci::Line>(PointMainCaret().y / vs.lineHeight);
			}
			subLine = std::clamp<Sci::Line>(subLine, 0, pcs->GetHeight(line) - 1);
			// Resolve one viewport, including the tail at EOF, before clamping.
			// Unknown following heights must not make a valid anchor appear too low.
			Sci::Line rows = pcs->GetHeight(line) - subLine;
			for (Sci::Line next = line + 1; rows <= LinesOnScreen() && next < pdoc->LinesTotal(); next++) {
				pdoc->EnsureStyledTo(pdoc->LineStart(next + 1));
				WrapOneLine(surface, next);
				rows += pcs->GetHeight(next);
			}
			for (Sci::Line previous = line; rows < LinesOnScreen() && previous > 0;) {
				WrapOneLine(surface, --previous);
				rows += pcs->GetHeight(previous);
			}
		} else {
			// A previously wrapped control may still have wrapped display heights.
			WrapLines(WrapScope::wsVisible);
		}
		// Measure the viewport that will actually be painted, including preceding
		// long rows when the anchor is near EOF. Measuring from the EOF row alone
		// can reveal a horizontal scrollbar only after completing the restore,
		// shrinking the viewport and clipping the caret on the next paint.
		const auto initialPosition = ScrollGeometry().Clamp({pcs->DisplayFromDocSub(line, subLine), request.documentLine < 0 ? 0 : request.verticalOffset});
		SetTopLine(initialPosition.row, initialPosition.offset);
		scrollToAfterWrap.reset();
		// Establish the shared canvas before following the caret. A wider later
		// visible line must not move an RTL caret offscreen after X is calculated.
		PrepareBidiCanvas();
		if (BidirectionalR2L() && !Wrapping() && bidiWidthsInvalid) return false;
		if (trackLineWidth && !Wrapping()) {
			const auto multipleLongRows = [this] {
				const auto [first, end] = VisibleDisplayRows(GetTextRectangle(), vs.lineHeight);
				Sci::Line previous = -1;
				unsigned candidates = 0;
				for (auto row = first; row < end; ++row) {
					if (pcs->IsDisplayGap(row)) continue;
					const auto candidate = pcs->DocFromDisplay(row);
					if (candidate == previous || row != pcs->DisplayFromDoc(candidate)) continue;
					previous = candidate; // Count physical text rows, not annotation subrows.
					if (pdoc->LineEnd(candidate) - pdoc->LineStart(candidate) >= 64 * 1024 &&
						view.CanDeferLeadingLayout(*this, vs, candidate) && ++candidates >= 2)
						return true;
				}
				return false;
			};
			// Keep the existing zero-X path. For nonzero explicit LTR anchors,
			// amortize snapshot/dispatch overhead across multiple long candidates.
			// A single long row and implicit interior carets stay exact. Recompute
			// on every retry because scrollbar layout can remove a candidate.
			const bool allowLeading = (request.horizontalOffset == 0 &&
				(request.documentLine >= 0 || sel.MainCaret() == 0)) ||
				(request.documentLine >= 0 && !BidirectionalR2L() && view.enableBackgroundLayout && multipleLongRows());
			const auto measured = BidirectionalR2L() ? std::max(bidiContentWidth, view.lineWidthMaxSeen) :
				MeasureVisibleLineWidth(allowLeading);
			if (measured < 0) return false;
			scrollWidth = std::max(scrollWidth, measured);
		}
		// Without a document anchor, make the current caret visible on both axes.
		int x = 0;
		if (!Wrapping()) {
			if (request.documentLine < 0) {
				const auto &visibleLayouts = view.llc.VisibleLayouts();
				const auto leading = visibleLayouts.find(0);
				auto *pending = sel.MainCaret() == 0 && leading != visibleLayouts.end() && leading->second ?
					leading->second->leadingLayout.get() : nullptr;
				bool confirmedLeadingCaret = pending != nullptr;
				if (pending && view.enableBackgroundLayout) {
					const auto *job = pending->job.get();
					// A descriptor precedes whole-row validation. In L2R mode,
					// byte zero of an RTL paragraph can be far to the visual right.
					confirmedLeadingCaret = pending->preview || (job && (job->PreviewReady() || job->Ready()));
					if (!confirmedLeadingCaret && !pending->backgroundFailed &&
						(!job || (!job->Ineligible() && !job->Failed()))) {
						// Full can bypass prefix publication. Its adoption must repair
						// this deferred viewport even before any text paint has run.
						pending->deferredPaint = true;
						QueueLeadingLayoutWork();
						return false;
					}
				}
				// Only verified leading geometry may omit an exact caret query.
				if (!confirmedLeadingCaret)
					x = XYScrollToMakeVisible(SelectionRange(sel.CaretForDisplay()), XYScrollOptions::horizontal, caretPolicies).xOffset;
			} else if (BidirectionalR2L()) {
				// A fresh editor may have a much narrower canvas than the previous
				// session. Project the saved leading offset onto the current text.
				const double rightOrigin = std::max(0.0, static_cast<double>(BidiLayoutWidth() - GetTextRectangle().Width()));
				x = static_cast<int>(std::clamp(std::round(rightOrigin - request.horizontalOffset * scale),
					0.0, std::min<double>(INT_MAX / 2, rightOrigin)));
			} else {
				x = static_cast<int>(std::min<double>(INT_MAX / 2, std::round(request.horizontalOffset * scale)));
			}
		}
		// LTR positions remain absolute while lazy measurement discovers the
		// extent. An anchored RTL restore instead clamps to its current canvas.
		if (trackLineWidth && !Wrapping() && (request.documentLine < 0 || !BidirectionalR2L())) {
			if (x > 0) scrollWidth = std::max(scrollWidth, x + GetHorizontalScrollRange().pageWidth);
		}
		// This explicit saved offset supersedes the pre-load font/DPI width
		// measurement, including while awaiting scrollbar layout.
		pendingWidthMeasure = WidthMeasure::none;
		SetScrollBars();
		// Scrollbars occupy an Auto row/column. Wait for their layout before
		// wrapping or clamping against the final text width and height.
		if (_mainWrapper->ScrollBarVisibility() != _layoutScrollBars) return false;
		const auto position = ScrollGeometry().Clamp({pcs->DisplayFromDocSub(line, subLine), request.documentLine < 0 ? 0 : request.verticalOffset});
		SetTopLine(position.row, position.offset);
		HorizontalScrollTo(x);
		SetVerticalScrollPos();
		_viewportRestore.reset();
		CaptureHorizontalViewport();
		Redraw();
		return true;
	}

	void ScintillaWinUI::DrawBit(RECT const &drawingBounds)
	{
		if (_idleFinalized || !_mainWrapper->IsDrawingVisible()) return;
		const auto sisNativeWithD2D{ _mainWrapper->SisNativeWithD2D() };
		const auto deviceLost = [](HRESULT result) noexcept {
			return result == DXGI_ERROR_DEVICE_REMOVED || result == DXGI_ERROR_DEVICE_RESET ||
				result == E_SURFACE_CONTENTS_LOST || result == D2DERR_RECREATE_TARGET;
		};

		winrt::com_ptr<IDXGISurface> surface;
		POINT surfaceOffset = { 0 };

		//Provide a pointer to IDXGISurface object to ISurfaceImageSourceNative::BeginDraw, and
		//draw into that surface using DirectX. Only the area specified for update in the
		//updateRect parameter is drawn.
		//
		//This method returns the point (x,y) offset of the updated target rectangle in the offset
		//parameter. You use this offset to determine where to draw into inside the IDXGISurface.
		HRESULT beginDrawHR = sisNativeWithD2D->BeginDraw(drawingBounds, __uuidof(::IDXGISurface), surface.put_void(), &surfaceOffset);
		if (FAILED(beginDrawHR) && !deviceLost(beginDrawHR))
		{
			// A failed BeginDraw provides no surface and has no matching EndDraw.
			Redraw();
			return;
		}
		if (deviceLost(beginDrawHR))
		{
			// For surface lost:
			// Handles what seems to be a XAML-specific issue https://github.com/Microsoft/Win2D/blob/master/winrt/lib/xaml/CanvasControl.cpp#L199
			// Always reproducible by disabling GPU in Device Manager
			// Sometimes reproducible by launching with debugger attached and switching virtual desktops (wait a few seconds before switching)
			// Sometimes reproducible by minimize and restoring repeatedly
			// See https://github.com/Microsoft/Win2D/issues/584
			// https://learn.microsoft.com/en-us/windows/uwp/gaming/directx-and-xaml-interop
			// That says you do not need to re-create the devices when E_SURFACE_CONTENTS_LOST but in testing it seems necessary
			// https://learn.microsoft.com/en-us/windows/uwp/gaming/handling-device-lost-scenarios

			_mainWrapper->CreateGraphicsDevices(true);
			InvalidateStyleRedraw(); // just Redraw() does not work
			return;
		}
		SurfaceDrawSession draw{ sisNativeWithD2D.get() };
		{
			const auto d2dDeviceContext{ _mainWrapper->D2dDeviceContext() };

			winrt::com_ptr<ID2D1Bitmap1> bitmap;
			winrt::check_hresult(d2dDeviceContext->CreateBitmapFromDxgiSurface(
				surface.get(), nullptr, bitmap.put()));
			draw.BeginD2D(d2dDeviceContext.get());
			d2dDeviceContext->SetTarget(bitmap.get());

			surfaceOffset.x -= drawingBounds.left;
			surfaceOffset.y -= drawingBounds.top;
			const auto offsetX = static_cast<float>(surfaceOffset.x);
			const auto offsetY = static_cast<float>(surfaceOffset.y);

			d2dDeviceContext->SetTransform(D2D1::Matrix3x2F::Translation(offsetX, offsetY));

			// Constrain the drawing only to the designated portion of the surface
			draw.PushClip(D2D1::RectF(
				static_cast<float>(drawingBounds.left), static_cast<float>(drawingBounds.top),
				static_cast<float>(drawingBounds.right), static_cast<float>(drawingBounds.bottom)));
			// Clear only the invalidated tile. Alpha backgrounds must replace
			// previous text/highlights instead of blending over stale pixels.
			d2dDeviceContext->Clear(D2D1::ColorF(0, 0.0f));

			auto surf{ Scintilla::Internal::Surface::Allocate(technology) };
			surf->Init(d2dDeviceContext.get(), _mainWrapper.get());
			//surf->SetUnicodeMode(true); // Todo: Figure out what to make this
			//surf->SetDBCSMode(0);  // Todo: Figure out what to make this
			surf->SetMode(SurfaceMode{ 65001, false }); // Todo: Ensure these values are good
			rcPaint = Scintilla::Internal::PRectangle(drawingBounds.left, drawingBounds.top, drawingBounds.right, drawingBounds.bottom);
			Paint(surf.get(), rcPaint);
			if (!_textPrefetchInPaint && !Wrapping() && !view.bufferedDraw && vs.lineHeight > 0 && CanPrefetchSourceText()) {
				_textPrefetchInPaint = true;
				// Collect the same immutable text fragments before they enter the
				// viewport. The empty clip prevents all ordinary foreground adornments
				// from affecting the current tile; the backend only requests pixels.
				surf->SetClip(PRectangle(0, 0, 0, 0));
				if (SetTextPrefetch(surf.get(), true)) {
					try {
						unsigned remaining = 2;
						view.PrefetchExpensiveText(surf.get(), *this, vs, GetClientRectangle(),
							_documentAttachmentGeneration, _documentRevision, remaining);
						auto ahead = GetTextRectangle();
						const auto height = ahead.Height();
						ahead.top = ahead.bottom;
						ahead.bottom += height * 2;
						view.PrefetchText(surf.get(), *this, vs, ahead, GetClientRectangle(), true, remaining);
						auto behind = GetTextRectangle();
						behind.bottom = behind.top;
						behind.top -= height * 2;
						view.PrefetchText(surf.get(), *this, vs, behind, GetClientRectangle(), false, remaining);
					} catch (...) {}
					SetTextPrefetch(surf.get(), false);
				}
				surf->PopClip();
			}

			// Paint the active diff region with the text so scrolling, gaps and DPI
			// always share the same geometry. The existing tile clip trims offscreen edges.
			const auto highlight = pcs->GetDisplayHighlight();
			if (highlight.count > 0 && ColourRGBA(highlight.colour).GetAlpha()) {
				const XYPOSITION scale = _mainWrapper->LogicalDpi() / 96.0;
				PRectangle frame = GetTextRectangle();
				frame.left = std::max<XYPOSITION>(0, frame.left - 2 * scale);
				frame.top = DisplayRowY(highlight.start, vs.lineHeight);
				frame.bottom = frame.top + static_cast<XYPOSITION>(highlight.count) * vs.lineHeight;
				if (frame.Width() > 2 * scale && frame.Intersects(rcPaint))
					surf->AlphaRectangle(frame, std::min<XYPOSITION>(4 * scale, frame.Height() / 2),
						FillStroke(ColourRGBA(0, 0, 0, 0), ColourRGBA(highlight.colour), scale));
			}

			// Destroy the local Surface before the session removes its outer clip.
		}

		const HRESULT result = draw.Finish();
		if (deviceLost(result))
		{
			_mainWrapper->CreateGraphicsDevices(true);
			InvalidateStyleRedraw();
			return;
		}
		winrt::check_hresult(result);
	}

	UINT ScintillaWinUI::CodePageOfDocument() const noexcept {
		return CodePageFromCharSet(vs.styles[StyleDefault].characterSet, pdoc->dbcsCodePage);
	}

	sptr_t ScintillaWinUI::GetTextLength() {
		if (pdoc->dbcsCodePage == 0 || pdoc->dbcsCodePage == CpUtf8) {
			return pdoc->CountUTF16(0, pdoc->Length());
		}
		// Count the number of UTF-16 code units line by line
		const UINT cpSrc = CodePageOfDocument();
		const Sci::Line lines = pdoc->LinesTotal();
		Sci::Position codeUnits = 0;
		std::string lineBytes;
		for (Sci::Line line = 0; line < lines; line++) {
			const Sci::Position start = pdoc->LineStart(line);
			const Sci::Position width = pdoc->LineStart(line+1) - start;
			lineBytes.resize(width);
			pdoc->GetCharRange(lineBytes.data(), start, width);
			codeUnits += WideCharLenFromMultiByte(cpSrc, lineBytes);
		}
		return codeUnits;
	}

	sptr_t ScintillaWinUI::GetText(uptr_t wParam, sptr_t lParam) {
		if (lParam == 0) {
			return GetTextLength();
		}
		if (wParam == 0) {
			return 0;
		}
		wchar_t *ptr = static_cast<wchar_t *>(PtrFromSPtr(lParam));
		if (pdoc->Length() == 0) {
			*ptr = L'\0';
			return 0;
		}
		const Sci::Position lengthWanted = wParam - 1;
		if (IsUnicodeMode()) {
			Sci::Position sizeRequestedRange = pdoc->GetRelativePositionUTF16(0, lengthWanted);
			if (sizeRequestedRange < 0) {
				// Requested more text than there is in the document.
				sizeRequestedRange = pdoc->Length();
			}
			std::string docBytes(sizeRequestedRange, '\0');
			pdoc->GetCharRange(docBytes.data(), 0, sizeRequestedRange);
			const size_t uLen = UTF16FromUTF8(docBytes, ptr, lengthWanted);
			ptr[uLen] = L'\0';
			return uLen;
		}
		// Not Unicode mode
		// Convert to Unicode using the current Scintilla code page
		// Retrieve as UTF-16 line by line
		const UINT cpSrc = CodePageOfDocument();
		const Sci::Line lines = pdoc->LinesTotal();
		Sci::Position codeUnits = 0;
		std::string lineBytes;
		std::wstring lineAsUTF16;
		for (Sci::Line line = 0; line < lines && codeUnits < lengthWanted; line++) {
			const Sci::Position start = pdoc->LineStart(line);
			const Sci::Position width = pdoc->LineStart(line + 1) - start;
			lineBytes.resize(width);
			pdoc->GetCharRange(lineBytes.data(), start, width);
			const Sci::Position codeUnitsLine = WideCharLenFromMultiByte(cpSrc, lineBytes);
			lineAsUTF16.resize(codeUnitsLine);
			const Sci::Position lengthLeft = lengthWanted - codeUnits;
			WideCharFromMultiByte(cpSrc, lineBytes, lineAsUTF16.data(), lineAsUTF16.length());
			const Sci::Position lengthToCopy = std::min(lengthLeft, codeUnitsLine);
			lineAsUTF16.copy(ptr + codeUnits, lengthToCopy);
			codeUnits += lengthToCopy;
		}
		ptr[codeUnits] = L'\0';
		return codeUnits;
	}

	bool ScintillaWinUI::SetText(std::wstring_view const &text)
	{
		// Todo: What about locks?

		if (text.size() == 0)
		{
			return 0;
		}
		UndoGroup ug(pdoc);
		pdoc->DeleteChars(0, pdoc->Length());
		SetEmptySelection(0);
		auto str{ EncodeWString(text) };
		pdoc->InsertString(0, str.c_str(), str.size());
		return 1;
	}

	// Replacement for the public Scintilla API StyleSetFore that does not ignore the alpha component
	void ScintillaWinUI::StyleSetForeTransparent(int style, ColourRGBA color)
	{
		vs.styles[style].fore = color;
	}

	// Replacement for the public Scintilla API StyleSetBack that does not ignore the alpha component
	void ScintillaWinUI::StyleSetBackTransparent(int style, ColourRGBA color)
	{
		vs.styles[style].back = color;
	}

	// Call after StyleSet*Transparent methods
	void ScintillaWinUI::PublicInvalidateStyleRedraw()
	{
		InvalidateStyleRedraw(false);
	}

	// Replacement for the public Scintilla API SetFoldMarginColour that does not ignore the alpha component
	void ScintillaWinUI::SetFoldMarginColorTransparent(bool useSetting, ColourRGBA back)
	{
		vs.foldmarginColour = useSetting ? back : std::optional<ColourRGBA>{};
		InvalidateStyleRedraw(false);
	}

	// Replacement for the public Scintilla API SetFoldMarginHiColour that does not ignore the alpha component
	void ScintillaWinUI::SetFoldMarginHiColorTransparent(bool useSetting, ColourRGBA fore)
	{
		vs.foldmarginHighlightColour = useSetting ? fore : std::optional<ColourRGBA>{};
		InvalidateStyleRedraw(false);
	}

	void ScintillaWinUI::StyleClearCustom()
	{
		// Reset all styles to be like the default style except the predefined styles.
		bool metricsChanged = false;
		for (size_t i = 0; i < vs.styles.size(); i++)
		{
			if (i < StyleDefault || i > STYLE_LASTPREDEFINED)
			{
				metricsChanged = metricsChanged || !vs.styles[i].EquivalentMetrics(vs.styles[StyleDefault]);
				vs.styles[i] = vs.styles[StyleDefault];
			}
		}
		if (metricsChanged) InvalidateTrackedScrollWidth(true);
	}

	void ScintillaWinUI::SetWndProc(std::function<LRESULT(winrt::Windows::Foundation::IInspectable const &, UINT, WPARAM, LPARAM)> wndProc)
	{
		_wndProc = wndProc;
	}

	void ScintillaWinUI::SetWndProcTag(winrt::Windows::Foundation::IInspectable const &tag)
	{
		_wndProcTag = tag;
	}

	winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation ScintillaWinUI::EffectFromState(winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation const &allowedOperations, winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers const &grfKeyState) const noexcept {
		// Control is for copy and alt is for move
		winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation dwEffect{ static_cast<int>(allowedOperations) & static_cast<int>(winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Move)
			? winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Move
			: (static_cast<int>(allowedOperations) & static_cast<int>(winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Copy)
				? winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Copy
				: winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::None) };
		if (static_cast<int>(grfKeyState) & static_cast<int>(winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers::Alt)
			&& static_cast<int>(allowedOperations) & static_cast<int>(winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Move))
		{
			dwEffect = winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Move;
		}
		if (static_cast<int>(grfKeyState) & static_cast<int>(winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers::Control)
			&& static_cast<int>(allowedOperations) & static_cast<int>(winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Copy))
		{
			dwEffect = winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Copy;
		}
		return dwEffect;
	}

	bool ScintillaWinUI::CanMutateForDrag() const noexcept
	{
		return !_idleFinalized && !_idleSuspended && dragDropEnabled &&
			!pdoc->IsReadOnly() && !HasTextStoreLock() && _mainWrapper->IsEnabled();
	}

	void ScintillaWinUI::DragEnter(winrt::Windows::ApplicationModel::DataTransfer::DataPackageView const &dataView, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation const &allowedOperations, winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers const &modifiers, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation &operation)
	{
		operation = winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::None;
		hasOKText = false;
		if (!CanMutateForDrag())
		{
			operation = winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::None;
			return;
		}

		hasOKText = dataView.Contains(winrt::Windows::ApplicationModel::DataTransfer::StandardDataFormats::Text());
		if (hasOKText)
		{
			operation = EffectFromState(allowedOperations, modifiers);
		}
	}

	void ScintillaWinUI::DragOver(winrt::Windows::Foundation::Point const &point, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation const &allowedOperations, winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers const &modifiers, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation &operation)
	{
		CancelSmoothScroll();
		operation = winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::None;
		try
		{
			if (!hasOKText || !CanMutateForDrag())
			{
				operation = winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::None;
				return;
			}

			operation = EffectFromState(allowedOperations, modifiers);

			// Update the cursor.
			SetDragPosition(SPositionFromLocation(Point{ point.X, point.Y }, false, false, UserVirtualSpace()));
		}
		catch (...)
		{
			errorStatus = Status::Failure;
		}
	}

	void ScintillaWinUI::DragLeave()
	{
		try
		{
			SetDragPosition(SelectionPosition(Sci::invalidPosition));
		}
		catch (...)
		{
			errorStatus = Status::Failure;
		}
	}

	winrt::Windows::Foundation::IAsyncOperation<winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation> ScintillaWinUI::DropAsync(winrt::Windows::Foundation::Point point, winrt::Windows::ApplicationModel::DataTransfer::DataPackageView dataView, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation allowedOperations, winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers modifiers)
	{
		auto lifetime = get_strong();
		using Operation = winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation;
		try
		{
			if (_idleFinalized) co_return Operation::None;
			SetDragPosition(SelectionPosition(Sci::invalidPosition));
			const auto operation = EffectFromState(allowedOperations, modifiers);
			if (!CanMutateForDrag() ||
				operation == Operation::None || !dataView.Contains(winrt::Windows::ApplicationModel::DataTransfer::StandardDataFormats::Text()))
			{
				co_return Operation::None;
			}

			const SelectionPosition movePos = SPositionFromLocation(Point{ point.X, point.Y }, false, false, UserVirtualSpace());
			const bool internalMove = inDragDrop == DragDrop::dragging && operation == Operation::Move;
			// An internal move deletes the source selection. It must still belong
			// to the payload captured at drag start, including before mouse release.
			const auto revision = internalMove ? _dragDocumentRevision : _documentRevision;
			const auto generation = internalMove ? _dragStartGeneration : _dragGeneration;
			const auto selection = internalMove ? _dragSelection : std::string{};
			if (internalMove && (_documentRevision != revision || _dragGeneration != generation || sel.ToString() != selection))
				co_return Operation::None;
			const auto text = co_await dataView.GetTextAsync();
			// Reject target edits while data is pending and recheck the drag source.
			if (text.empty() || !CanMutateForDrag() || _dragGeneration != generation ||
				_documentRevision != revision || (internalMove &&
					(inDragDrop != DragDrop::dragging || sel.ToString() != selection)))
			{
				co_return Operation::None;
			}
			const auto encoded = EncodeWString(std::wstring_view(text));
			DropAt(movePos, encoded, operation == Operation::Move, false);
			// A rejected insertion must not authorize deletion in another editor.
			if (!internalMove && _documentRevision == revision) co_return Operation::None;
			co_return operation;
		}
		catch (winrt::hresult_error const &)
		{
			// An unavailable data provider rejects this drop, not subsequent edits.
		}
		catch (...)
		{
			errorStatus = Status::Failure;
		}
		co_return Operation::None;
	}

	// WinUI Todo: consider overriding DragThreshold

	void ScintillaWinUI::StartDrag()
	{
		DoDragAsync();
	}

	winrt::fire_and_forget ScintillaWinUI::DoDragAsync()
	{
		auto lifetime = get_strong();
		if (!_dragPointer)
		{
			co_return;
		}
		inDragDrop = DragDrop::dragging;
		dropWentOutside = true;
		//Platform::DebugPrintf("About to DoDragDrop %x %x\n", pDataObject, pDropSource);
		try
		{
			const auto revision = _documentRevision;
			const auto generation = _dragGeneration;
			// SelectionRevision also advances when the drag caret is repainted.
			// Compare actual ranges, selection mode and main selection instead.
			const auto selection = sel.ToString();
			_dragDocumentRevision = revision;
			_dragStartGeneration = generation;
			_dragSelection = selection;
			const auto operation{ co_await _mainWrapper->StartDragAsync(_dragPointer) };
			//Platform::DebugPrintf("DoDragDrop = %x\n", hr);
			if (operation == winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Move && dropWentOutside &&
				CanMutateForDrag() && _dragGeneration == generation &&
				_documentRevision == revision && sel.ToString() == selection)
			{
				// Remove dragged out text
				ClearSelection();
			}
		}
		catch (winrt::hresult_error const &)
		{
		}
		catch (...)
		{
			errorStatus = Status::Failure;
		}
		inDragDrop = DragDrop::none;
		_dragPointer = nullptr;
		_dragSelection.clear();
		if (!_idleFinalized) SetDragPosition(SelectionPosition(Sci::invalidPosition));
	}

	std::string_view ScintillaWinUI::GetDragData()
	{
		return drag.AsView();
	}

	LRESULT ScintillaWinUI::SendMessage(UINT msg, WPARAM wParam, LPARAM lParam)
	{
		if (!_wndProc)
			return 0;
		// A weak reference remains assigned after its target expires. Idle
		// work may run while final_release is queued to the owning apartment.
		// Resolve once and retain the owner throughout notification delivery.
		const auto owner = _wndProcTag.get();
		return owner ? _wndProc(owner, msg, wParam, lParam) : 0;
	}

	sptr_t ScintillaWinUI::DirectFunction(
		sptr_t ptr, UINT iMessage, uptr_t wParam, sptr_t lParam)
	{
		ScintillaWinUI *sci = static_cast<ScintillaWinUI *>(PtrFromSPtr(ptr));
		//PLATFORM_ASSERT(::GetCurrentThreadId() == ::GetWindowThreadProcessId(sci->MainHWND(), nullptr));
		return sci->WndProc(static_cast<Message>(iMessage), wParam, lParam);
	}

	sptr_t ScintillaWinUI::DirectStatusFunction(
		sptr_t ptr, UINT iMessage, uptr_t wParam, sptr_t lParam, int *pStatus)
	{
		ScintillaWinUI *sci = static_cast<ScintillaWinUI *>(PtrFromSPtr(ptr));
		//PLATFORM_ASSERT(::GetCurrentThreadId() == ::GetWindowThreadProcessId(sci->MainHWND(), nullptr));
		const sptr_t returnValue = sci->WndProc(static_cast<Message>(iMessage), wParam, lParam);
		*pStatus = static_cast<int>(sci->errorStatus);
		return returnValue;
	}

	// We need to tell TSF the document has changed here because no modified event is sent
	sptr_t ScintillaWinUI::OnSetDocPointer(uptr_t wParam, sptr_t lParam)
	{
		const auto document{ static_cast<Document *>(static_cast<IDocumentEditable *>(PtrFromSPtr(lParam))) };
		if (document == pdoc)
			return 0;
		if (_journal) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		++_documentAttachmentGeneration;
		_scrollSelection.reset();
		FinishCoreTextComposition();
		const auto oldLen{ DocPositionToAcp(pdoc->Length()) };
		auto previous = pdoc;
		previous->AddRef();
		auto releasePrevious = [](Document *value) { value->Release(); };
		std::unique_ptr<Document, decltype(releasePrevious)> previousOwner(previous, releasePrevious);
		if (document)
			document->AllocateLineCharacterIndex(LineCharacterIndexType::Utf16);
		sptr_t ret;
		try
		{
			ret = __super::WndProc(Message::SetDocPointer, wParam, lParam);
		}
		catch (...)
		{
			if (document && pdoc != document) document->ReleaseLineCharacterIndex(LineCharacterIndexType::Utf16);
			throw;
		}
		previous->ReleaseLineCharacterIndex(LineCharacterIndexType::Utf16);
		_redrawPendingLeadingLayouts = false;
		_viewportRestore.reset();
		_displayViewport.reset();
		_horizontalViewport.reset();
		_syntaxState.reset();
		_syntaxMemoryPaused = false;
		++_documentRevision;
		_documentSequence = 0;

		if (!document)
		{
			pdoc->AllocateLineCharacterIndex(LineCharacterIndexType::Utf16);
		}
		if (!pdoc->IsCollectingUndo())
		{
			pdoc->SetUndoCollection(true);
		}
		const auto newLen{ DocPositionToAcp(pdoc->Length()) };
		TS_TEXTCHANGE chg{};
		chg.acpStart = 0;
		if (!TextStoreConversions::TryAcp(oldLen, chg.acpOldEnd) ||
			!TextStoreConversions::TryAcp(newLen, chg.acpNewEnd)) return ret;
		if (_tsfCore)
		{
			_editContext.NotifyTextChanged(winrt::Windows::UI::Text::Core::CoreTextRange{ chg.acpStart, chg.acpOldEnd }, chg.acpNewEnd - chg.acpStart, winrt::Windows::UI::Text::Core::CoreTextRange{ static_cast<int32_t>(DocPositionToAcp(SelectionStart().Position())), static_cast<int32_t>(DocPositionToAcp(SelectionEnd().Position())) });
		}
		else if (_tfTextStoreACPSink && _lock == NONE)
		{
			_tfTextStoreACPSink->OnTextChange(0, &chg);
			_tfTextStoreACPSink->OnSelectionChange(); // Todo: Do we need to notify selection change?
		}

		return ret;
	}

	sptr_t ScintillaWinUI::WndProc(Message iMessage, uptr_t wParam, sptr_t lParam)
	{
		// Getters leave motion untouched. Explicit navigation and metric changes
		// supersede it, including requests that happen to keep the current row.
		switch (iMessage) {
		case Message::SetFirstVisibleLine:
		case Message::SetXOffset:
		case Message::LineScroll:
		case Message::ScrollVertical:
		case Message::ScrollCaret:
		case Message::VerticalCentreCaret:
		case Message::ScrollRange:
		case Message::ScrollToStart:
		case Message::ScrollToEnd:
		case Message::GotoPos:
		case Message::GotoLine:
		case Message::SetDocPointer:
		case Message::SetZoom:
		case Message::ZoomIn:
		case Message::ZoomOut:
		case Message::SetWrapMode:
		case Message::SetBidirectional:
		case Message::StyleSetSize:
		case Message::StyleSetSizeFractional:
		case Message::StyleSetFont:
		case Message::SetSel:
		case Message::SetEmptySelection:
		case Message::SetSelectionStart:
		case Message::SetSelectionEnd:
		case Message::SetCurrentPos:
		case Message::SetAnchor:
			CancelSmoothScroll();
			break;
		case Message::LineScrollUp:
		case Message::LineScrollDown:
			CancelSmoothScroll();
			if (!BeginScrollInteraction()) return 0;
			break;
		default: break;
		}
		const bool atomicReplacement = pdoc->InAtomicReplacement();
		const bool modifying = pdoc->ModificationInProgress();
		if (_readLeases != 0 || modifying)
		{
			if (iMessage == Message::SetReadOnly ||
				iMessage == Message::SetDocPointer || iMessage == Message::GetDocPointer ||
				iMessage == Message::GetCharacterPointer || iMessage == Message::GetRangePointer ||
				iMessage == Message::Allocate || iMessage == Message::AllocateLines ||
				iMessage == Message::AllocateLineCharacterIndex || iMessage == Message::ReleaseLineCharacterIndex ||
				iMessage == Message::SetCodePage)
				winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		}
		if (_journal && iMessage == Message::SetCodePage && wParam != CpUtf8)
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (_journal && (iMessage == Message::SetEOLMode || iMessage == Message::ConvertEOLs) &&
			wParam != static_cast<uptr_t>(EndOfLine::Cr)) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (atomicReplacement || _readLeases != 0)
		{
			// Prepared text pointers and cloned undo state remain valid through
			// synchronous notifications. A callback may inspect the document,
			// but cannot retire or alter the transaction's backing storage.
			switch (iMessage)
			{
			case Message::ChangeInsertion:
			case Message::SetEOLMode:
			case Message::ConvertEOLs:
			case Message::SetReadOnly:
			case Message::SetUndoCollection:
			case Message::EmptyUndoBuffer:
			case Message::BeginUndoAction:
			case Message::EndUndoAction:
			case Message::AddUndoAction:
			case Message::SetUndoSavePoint:
			case Message::SetUndoDetach:
			case Message::SetUndoTentative:
			case Message::SetUndoCurrent:
			case Message::PushUndoActionType:
			case Message::ChangeLastUndoActionText:
			case Message::SetUndoSelectionHistory:
			case Message::SetSavePoint:
				winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
			default: break;
			}
		}
		if (modifying)
		{
			// Synchronous observers still borrow insertion/deletion bytes from
			// undo storage. Keep that storage intact through the entire dispatch.
			switch (iMessage)
			{
			case Message::SetUndoCollection:
			case Message::EmptyUndoBuffer:
			case Message::SetUndoCurrent:
			case Message::PushUndoActionType:
			case Message::ChangeLastUndoActionText:
				winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
			default: break;
			}
		}
		// Todo: Consider implementing these
		/*
		case Message::GrabFocus:
		case Message::SetTechnology:
		case Message::SetBidirectional:
		case Message::TargetAsUTF8:
		case Message::EncodedFromUTF8:
		*/

		switch (iMessage)
		{
#ifdef _DEBUG
		case Message::PrivateLexerCall:
		{
			// Private debug-only fault injection; absent from release/WinRT API.
			constexpr uptr_t FailStyleAllocation = 0x4E500001;
			constexpr uptr_t FailSyntaxAllocation = 0x4E500002;
			constexpr uptr_t ConcurrentReadLeaseRelease = 0x4E500005;
			constexpr uptr_t NotifyFinalizedFocus = 0x4E500006;
			if (wParam == FailStyleAllocation) { FailStyleAllocationForTesting(static_cast<int>(lParam)); return 0; }
			if (wParam == FailSyntaxAllocation) { WinUIEditor::FailSyntaxAllocationForTesting(static_cast<WinUIEditor::SyntaxFaultPoint>(lParam)); return 0; }
			if (wParam == NotifyFinalizedFocus)
			{
				NotifyFocus(false);
				ClaimSelection();
				return 1;
			}
			if (wParam == ConcurrentReadLeaseRelease)
			{
				if (_readLeases != 0) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
				constexpr size_t workers = 8;
				constexpr size_t rounds = 2048;
				const bool originallyReadOnly = pdoc->IsReadOnly();
				std::latch start{1};
				std::barrier<> releases{static_cast<std::ptrdiff_t>(workers + 1)};
				bool abort = false;
				std::array<std::jthread, workers> threads;
				try
				{
					for (auto &thread : threads)
						thread = std::jthread([&]()
						{
							start.wait();
							if (abort) return;
							for (size_t round = 0; round < rounds; ++round)
							{
								releases.arrive_and_wait();
								// Exercise the real disconnect cleanup while UI is
								// parked at the barrier, so no edits can race it.
								ReleaseReadLease();
								releases.arrive_and_wait();
							}
						});
				}
				catch (...)
				{
					abort = true;
					start.count_down();
					throw;
				}
				start.count_down();
				bool restored = true;
				for (size_t round = 0; round < rounds; ++round)
				{
					for (size_t index = 0; index < workers; ++index) AcquireReadLease();
					releases.arrive_and_wait();
					releases.arrive_and_wait();
					restored &= _readLeases == 0 && pdoc->IsReadOnly() == originallyReadOnly;
				}
				for (auto &thread : threads) thread.join();
				if (!restored) winrt::throw_hresult(E_FAIL);
				return workers * rounds;
			}
			return __super::WndProc(iMessage, wParam, lParam);
		}
#endif
		case Message::SetUndoCollection:
		case Message::EmptyUndoBuffer:
		case Message::SetUndoCurrent:
		case Message::SetUndoTentative:
		{
			// Composition rollback addresses retained undo actions. Finish before
			// a caller replaces that history or its current/tentative boundaries.
			FinishCoreTextComposition();
			return __super::WndProc(iMessage, wParam, lParam);
		}
		case Message::GetDirectFunction:
			return reinterpret_cast<sptr_t>(DirectFunction);

		case Message::GetDirectStatusFunction:
			return reinterpret_cast<sptr_t>(DirectStatusFunction);

		case Message::GetDirectPointer:
			return reinterpret_cast<sptr_t>(this);

		case Scintilla::Message::SetBidirectional:
		{
			if (wParam > static_cast<uptr_t>(Bidirectional::R2L) ||
				bidirectional == static_cast<Bidirectional>(wParam)) return 0;
			_displayViewport.reset();
			_horizontalViewport.reset();
			bidirectional = static_cast<Bidirectional>(wParam);
			lastXChosen.reset();
			InvalidateStyleRedraw(false);
			ResetTrackedScrollWidth();
			HorizontalScrollTo(0);
			// Resolve alignment and the caret against the final viewport size.
			// Preserve an explicit restore already waiting for its first paint.
			if (!_viewportRestore) _viewportRestore = { 0, -1, 0 };
			SetScrollBars();
		}
		return 0;

		case Message::SetDocPointer:
			return OnSetDocPointer(wParam, lParam);

		case Message::ClearSelections:
		case Message::SetSelection:
		case Message::AddSelection:
		case Message::DropSelectionN:
		case Message::SetMainSelection:
		case Message::SetSelectionNCaret:
		case Message::SetSelectionNAnchor:
		case Message::SetSelectionNCaretVirtualSpace:
		case Message::SetSelectionNAnchorVirtualSpace:
		case Message::SetSelectionNStart:
		case Message::SetSelectionNEnd:
		case Message::SetRectangularSelectionCaret:
		case Message::SetRectangularSelectionAnchor:
		case Message::SetRectangularSelectionCaretVirtualSpace:
		case Message::SetRectangularSelectionAnchorVirtualSpace:
		case Message::RotateSelection:
		case Message::SwapMainAnchorCaret:
		case Message::SetSelectionSerialized:
		{
			CancelSmoothScroll();
			// These APIs change sel directly, bypassing Editor::SetSelection.
			// Publish the completed main range before another key reaches TSF;
			// waiting for UpdateUI lets it insert at the previous caret instead.
			const auto previous = sel.RangeMain();
			const auto result = __super::WndProc(iMessage, wParam, lParam);
			const auto &current = sel.RangeMain();
			if (current.caret.Position() != previous.caret.Position() ||
				current.anchor.Position() != previous.anchor.Position())
				ClaimSelection();
			return result;
		}

		case Message::SetWrapMode:
			if (wParam != static_cast<uptr_t>(Wrap::None)) {
				_displayViewport.reset();
				_horizontalViewport.reset();
			} else if (Wrapping() && BidirectionalR2L() && !_viewportRestore && !_displayViewport) {
				// Wrapped rows have no horizontal pan. Start the unwrapped canvas
				// at its leading edge once the new measurements are available.
				_horizontalViewport = { 0, _mainWrapper->LogicalDpi() / 96.0, 0 };
			}
			return __super::WndProc(iMessage, wParam, lParam);

		case Message::SetXOffset:
		{
			// This API specifies absolute pixels, even when its value is unchanged.
			// Resolve a newly scrolled-to canvas before recording that intention.
			PrepareBidiCanvas();
			const auto result = __super::WndProc(iMessage, wParam, lParam);
			CaptureHorizontalViewport();
			return result;
		}

		case Message::ClearAll:
		case Message::SetText:
			if (!pdoc->IsReadOnly() && (iMessage == Message::ClearAll || lParam != 0))
			{
				FinishCoreTextComposition();
				_horizontalViewport.reset();
			}
			return __super::WndProc(iMessage, wParam, lParam);

		case Message::SetMarginWidthN:
		{
			const auto result{ __super::WndProc(iMessage, wParam, lParam) };
			UpdateScrollBarLayout();
			return result;
		}

		default:
			return __super::WndProc(iMessage, wParam, lParam);
		}
	}

	void ScintillaWinUI::AcquireReadLease()
	{
		if (pdoc->ModificationInProgress() || pdoc->UndoSequenceDepth() != 0 || pdoc->TentativeActive())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (_readLeases.fetch_add(1, std::memory_order_relaxed) == 0)
		{
			_readOnlyBeforeLease = pdoc->IsReadOnly();
			pdoc->SetReadOnly(true);
			pdoc->SetReadLease(true);
		}
	}

	std::unique_ptr<WinUIEditor::EditorStateWriter> ScintillaWinUI::CaptureEditorState()
	{
		if (!_readLeases || IsComposing() || sel.Tentative() ||
			undoSelectionHistoryOption != UndoSelectionHistoryOption::Disabled ||
			changeHistoryOption != ChangeHistoryOption::Disabled)
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		auto position = [](const SelectionPosition &p) -> WinUIEditor::EditorStatePosition {
			return {static_cast<uint64_t>(p.Position()), static_cast<uint64_t>(p.VirtualSpace()), p.TrailingEdge()};
		};
		auto range = [&](const SelectionRange &r) -> WinUIEditor::EditorStateRange {
			return {position(r.caret), position(r.anchor)};
		};
		WinUIEditor::EditorViewState state;
		state.selections.reserve(sel.Count());
		for (size_t i = 0; i < sel.Count(); ++i) state.selections.push_back(range(sel.Range(i)));
		// A stream selection's unused rectangle may still contain the invalid sentinel.
		state.rectangle = sel.IsRectangular() ? range(sel.RectangularCopy()) : state.selections[sel.Main()];
		state.main = static_cast<uint32_t>(sel.Main());
		state.mode = static_cast<uint32_t>(sel.selType);
		state.moveExtends = sel.MoveExtends();
		state.tabWidth = pdoc->tabInChars;
		state.indent = pdoc->indentInChars;
		state.readOnly = _readOnlyBeforeLease;
		state.useTabs = pdoc->useTabs;
		state.overtype = inOverstrike;
		state.additionalSelectionTyping = additionalSelectionTyping;
		state.virtualSpaceOptions = static_cast<uint32_t>(virtualSpaceOptions);
		state.multiPaste = static_cast<uint32_t>(multiPasteMode);
		state.hasPreferredX = lastXChosen.has_value();
		if (lastXChosen) {
			state.preferredXDips = lastXChosen->offset / (_mainWrapper->LogicalDpi() / 96.0);
			state.preferredFromRight = lastXChosen->fromRight;
		}
		return std::make_unique<WinUIEditor::EditorStateWriter>(*pdoc, DocumentSequence(), state);
	}

	void ScintillaWinUI::PublishEditorState(WinUIEditor::EditorState state)
	{
		if (state.documentLength != static_cast<uint64_t>(pdoc->Length()) || state.sequence != DocumentSequence() ||
			_readLeases || IsComposing() || HasTextStoreLock() || !pdoc->CanReplaceUndoHistory() ||
			undoSelectionHistoryOption != UndoSelectionHistoryOption::Disabled)
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		auto position = [](const WinUIEditor::EditorStatePosition &p) {
			SelectionPosition result(static_cast<Sci::Position>(p.position), static_cast<Sci::Position>(p.virtualSpace));
			result.SetTrailingEdge(p.trailing);
			return result;
		};
		auto range = [&](const WinUIEditor::EditorStateRange &r) { return SelectionRange(position(r.caret), position(r.anchor)); };
		const auto &savedView = state.view;
		Selection prepared;
		prepared.SetSelection(range(savedView.selections.front()));
		for (size_t i = 1; i < savedView.selections.size(); ++i) prepared.AddSelectionWithoutTrim(range(savedView.selections[i]));
		prepared.SetMain(savedView.main);
		prepared.selType = static_cast<Selection::SelTypes>(savedView.mode);
		prepared.Rectangular() = range(savedView.rectangle);
		prepared.SetMoveExtends(savedView.moveExtends);
		// All allocation and validation precedes this publication. No text edits or
		// journal entries are generated while installing the live editing state.
		pdoc->ReplaceUndoHistory(std::move(state.undo), state.collectingUndo);
		sel = std::move(prepared);
		pdoc->tabInChars = savedView.tabWidth;
		pdoc->indentInChars = savedView.indent;
		pdoc->actualIndentInChars = savedView.indent ? savedView.indent : savedView.tabWidth;
		pdoc->useTabs = savedView.useTabs;
		pdoc->SetReadOnly(savedView.readOnly);
		inOverstrike = savedView.overtype;
		additionalSelectionTyping = savedView.additionalSelectionTyping;
		virtualSpaceOptions = static_cast<VirtualSpace>(savedView.virtualSpaceOptions);
		multiPasteMode = static_cast<MultiPaste>(savedView.multiPaste);
		lastXChosen = savedView.hasPreferredX ? std::optional<TextPositionX>{{savedView.preferredXDips *
			(_mainWrapper->LogicalDpi() / 96.0), savedView.preferredFromRight}} : std::nullopt;
		CancelSmoothScroll();
		ContainerNeedsUpdate(Update::Selection);
		InvalidateStyleRedraw();
		ClaimSelection();
	}

	std::pair<Sci::Line, Sci::Line> ScintillaWinUI::AutomationVisibleDisplayRows() {
		// Resolve pending layout just like range geometry does. Reflow can change
		// display row numbers, but preserves the logical top-line anchor. Never
		// cache the last paint: synchronous edits/resize may already supersede it.
		RefreshStyleData();
		WrapLines(WrapScope::wsVisible);
		return VisibleDisplayRows(GetTextRectangle(), vs.lineHeight);
	}

	std::vector<PRectangle> ScintillaWinUI::AutomationRangeRectangles(
		Sci::Position start, Sci::Position end, bool *clipped) {
		NOTEPADS_EDITOR_TRACE(automationTrace, AutomationRangeRectangles);
		if (clipped) *clipped = false;
		auto markClipped = [&] { if (clipped) *clipped = true; };
		std::vector<PRectangle> rectangles;
		const auto length = pdoc->Length();
		start = pdoc->MovePositionOutsideChar(std::clamp(start, Sci::Position{0}, length), -1, false);
		end = pdoc->MovePositionOutsideChar(std::clamp(end, start, length), 1, false);
		RefreshStyleData();
		WrapLines(WrapScope::wsVisible);
		PrepareBidiCanvas();
		const PRectangle viewport = GetTextRectangle();
		if (viewport.Empty() || vs.lineHeight <= 0 || pcs->LinesDisplayed() <= 0) {
			markClipped();
			return rectangles;
		}
		const auto [firstDisplay, endDisplay] = VisibleDisplayRows(viewport, vs.lineHeight);
		if (firstDisplay == endDisplay) return rectangles;
		const Sci::Line firstVisible = pcs->DocFromDisplay(firstDisplay);
		const Sci::Line lastVisible = pcs->DocFromDisplay(endDisplay - 1);
		const Sci::Line startLine = pdoc->SciLineFromPosition(start);
		const Sci::Line endLine = pdoc->SciLineFromPosition(end > start ? end - 1 : end);
		if (startLine < firstVisible || endLine > lastVisible) markClipped();
		const Sci::Line first = std::max(startLine, firstVisible);
		const Sci::Line last = std::min(endLine, lastVisible);
		if (first > last) return rectangles;
		pdoc->EnsureStyledTo(pdoc->LineStart(last + 1));
		RefreshStyleData();
		AutoSurface surface(this);
		if (!surface) return rectangles;
		auto append = [&](PRectangle rectangle) {
			const PRectangle visible{
				std::max(rectangle.left, viewport.left), std::max(rectangle.top, viewport.top),
				std::min(rectangle.right, viewport.right), std::min(rectangle.bottom, viewport.bottom) };
			if (visible != rectangle) markClipped();
			if (!visible.Empty()) rectangles.push_back(visible);
		};
		auto appendCaret = [&](Point point) {
			// A caret at the right alignment edge still occupies one visible pixel.
			if (point.x >= viewport.left && point.x <= viewport.right)
				point.x = std::min(point.x, viewport.right - 1);
			append(PRectangle{point.x, point.y, point.x + 1, point.y + vs.lineHeight});
		};
		Sci::Line previousLine = first - 1;
		for (Sci::Line display = firstDisplay; display < endDisplay;) {
			if (pcs->IsDisplayGap(display)) { ++display; continue; }
			const Sci::Line line = pcs->DocFromDisplay(display);
			display = std::max(display + 1, pcs->DisplayLastFromDoc(line) + 1);
			if (line < first || line > last) continue;
			if (line > previousLine + 1) markClipped(); // Folded document rows.
			previousLine = line;
			const auto ll = view.RetrieveLineLayout(line, *this);
			if (!ll) { markClipped(); continue; }
			view.LayoutLine(*this, surface, vs, ll.get(), wrapWidth);
			const Sci::Position lineStart = pdoc->LineStart(line);
			const auto localStart = static_cast<int>(std::clamp<Sci::Position>(start - lineStart, 0, ll->numCharsBeforeEOL));
			const auto localEnd = static_cast<int>(std::clamp<Sci::Position>(end - lineStart, 0, ll->numCharsBeforeEOL));
			const XYPOSITION originX = vs.TextStart(BidirectionalR2L()) - xOffset;
			const XYPOSITION originY = DisplayRowY(pcs->DisplayFromDoc(line), vs.lineHeight);
			if (ll->paragraph) {
				if (localStart == localEnd) {
					const auto displayCaret = sel.CaretForDisplay();
					const bool trailing = start == end && start == displayCaret.Position() && displayCaret.TrailingEdge();
					const auto point = ll->paragraph->CaretPoint({static_cast<size_t>(localStart), trailing});
					appendCaret(Point{originX + point.x, originY + point.y});
				} else {
					// Bound a whole-document query to the visible paragraph rows,
					// even when one long physical line wraps thousands of times.
					const auto rows = ll->paragraph->Lines();
					const auto finalRow = static_cast<Sci::Line>(rows.size()) - 1;
					const auto firstRow = std::clamp<Sci::Line>(firstDisplay - pcs->DisplayFromDoc(line), 0, finalRow);
					const auto lastRow = std::clamp<Sci::Line>(endDisplay - 1 - pcs->DisplayFromDoc(line), firstRow, finalRow);
					const auto visibleStart = std::max<size_t>(localStart, rows[firstRow].start);
					const auto visibleEnd = std::min<size_t>(localEnd, rows[lastRow].start + rows[lastRow].length);
					if (visibleStart != localStart || visibleEnd != localEnd) markClipped();
					if (visibleStart >= visibleEnd) continue;
					for (const auto &fragment : ll->paragraph->RangeRectangles(visibleStart, visibleEnd))
						append(PRectangle{originX + fragment.left, originY + fragment.top,
							originX + fragment.left + fragment.width, originY + fragment.top + fragment.height});
				}
				continue;
			}
			if (localStart == localEnd) {
				const auto point = ll->PointFromPosition(localStart, vs.lineHeight, PointEnd::start);
				appendCaret(Point{originX + point.x, originY + point.y});
				continue;
			}
			// The fast LTR path still needs one clipped rectangle for each wrapped
			// row, with endpoints relative to that row rather than the whole line.
			const int firstSubLine = static_cast<int>(std::clamp<Sci::Line>(firstDisplay - pcs->DisplayFromDoc(line), 0, ll->lines - 1));
			const int lastSubLine = static_cast<int>(std::clamp<Sci::Line>(endDisplay - 1 - pcs->DisplayFromDoc(line), firstSubLine, ll->lines - 1));
			if (localStart < ll->LineStart(firstSubLine) || localEnd > ll->LineLastVisible(lastSubLine, LineLayout::Scope::includeEnd)) markClipped();
			for (int subLine = firstSubLine; subLine <= lastSubLine; ++subLine) {
				const auto row = ll->SubLineRange(subLine, LineLayout::Scope::includeEnd);
				const auto from = std::max<Sci::Position>(localStart, row.start);
				const auto to = std::min<Sci::Position>(localEnd, row.end);
				if (from >= to) continue;
				const auto indent = subLine > 0 ? ll->wrapIndent : 0;
				const auto left = originX + indent + ll->GetWidth(from, row.start);
				const auto right = originX + indent + ll->GetWidth(to, row.start);
				const auto top = originY + subLine * vs.lineHeight;
				append(PRectangle{left, top, right, top + vs.lineHeight});
			}
		}
		if (previousLine < last) markClipped();
		return rectangles;
	}

	Range ScintillaWinUI::AutomationFindText(Sci::Position start, Sci::Position end, std::wstring_view text, bool backward, bool ignoreCase) {
		// Search the live document without changing the user's selection, target,
		// search flags or viewport, and without copying the entire range into UIA.
		start = pdoc->MovePositionOutsideChar(start, 1, false);
		end = pdoc->MovePositionOutsideChar(end, -1, false);
		if (start >= end || text.empty()) return Range(-1, -1);
		if (text.size() > static_cast<size_t>(std::numeric_limits<int>::max()))
			winrt::throw_hresult(E_INVALIDARG);
		const auto codePage = CodePageOfDocument();
		const auto encoded = StringEncode(text, codePage);
		// A query must survive conversion exactly: default substitutions and
		// best-fit mappings could otherwise find unrelated text. This also
		// rejects malformed UTF-16 instead of searching for its replacement.
		if (encoded.empty() || StringDecode(encoded, codePage) != text) return Range(-1, -1);
		if (encoded.size() > static_cast<size_t>(std::numeric_limits<Sci::Position>::max()))
			winrt::throw_hresult(E_INVALIDARG);
		auto length = static_cast<Sci::Position>(encoded.size());
		if (!pdoc->HasCaseFolder()) pdoc->SetCaseFolder(CaseFolderForEncoding());
		const auto position = pdoc->FindText(backward ? end : start, backward ? start : end,
			encoded.data(), ignoreCase ? FindOption::None : FindOption::MatchCase, &length);
		return position < 0 ? Range(-1, -1) : Range(position, position + length);
	}

	std::pair<Range, Sci::Position> ScintillaWinUI::FindLiteralSlice(Sci::Position start, std::string_view text, bool matchCase, bool wholeWord) {
		start = pdoc->MovePositionOutsideChar(start, 1, false);
		const auto end = pdoc->Length();
		if (start >= end || text.empty()) return {Range(-1, -1), end};
		// Bound comparison work as well as scanned bytes. In particular, a long
		// repeated prefix must not turn one UI slice into quadratic work. The
		// fourfold allowance covers Unicode case-fold expansion; the API caps
		// pattern size separately, including its per-call folding allocation.
		const auto span = static_cast<Sci::Position>(std::clamp(size_t{256 * 1024} / (text.size() * 4), size_t{4}, size_t{32 * 1024}));
		const auto next = pdoc->MovePositionOutsideChar(start + std::min(span, end - start), -1, false);
		if (!pdoc->HasCaseFolder()) pdoc->SetCaseFolder(CaseFolderForEncoding());
		auto length = static_cast<Sci::Position>(text.size());
		const auto flags = (matchCase ? FindOption::MatchCase : FindOption::None) |
			(wholeWord ? FindOption::WholeWord : FindOption::None);
		const auto found = pdoc->FindText(start, end, text.data(), flags, &length, next);
		return {found < 0 ? Range(-1, -1) : Range(found, found + length), next};
	}

	Range ScintillaWinUI::AutomationUnitRange(Sci::Position position, bool word) {
		const auto length = pdoc->Length();
		position = std::clamp(position, Sci::Position{0}, length);
		position = pdoc->MovePositionOutsideChar(position, -1, false);
		if (length == 0)
			return Range(length, length);
		if (word) {
			if (position == length)
				position -= pdoc->CharacterBefore(position).widthBytes;
			// UIA words include their trailing separators. Keep an initial run
			// of separators as a unit of its own, without copying document text.
			auto isWord = [&](CharacterExtracted character) {
				return pdoc->WordCharacterClass(character.character) == CharacterClass::word;
			};
			auto start = position;
			if (!isWord(pdoc->CharacterAfter(start))) {
				while (start > 0 && !isWord(pdoc->CharacterBefore(start)))
					start -= pdoc->CharacterBefore(start).widthBytes;
			}
			while (start > 0 && isWord(pdoc->CharacterBefore(start)))
				start -= pdoc->CharacterBefore(start).widthBytes;
			auto end = start;
			while (end < length && isWord(pdoc->CharacterAfter(end)))
				end += pdoc->CharacterAfter(end).widthBytes;
			while (end < length && !isWord(pdoc->CharacterAfter(end)))
				end += pdoc->CharacterAfter(end).widthBytes;
			return Range(start, end);
		}

		// Use layout offsets directly: display rows may contain diff padding,
		// and caret line-end commands stop before a wrapped row's last character.
		// Match normal wrapping: style transitions themselves are word-wrap
		// opportunities, even when adjacent styles use identical font metrics.
		pdoc->EnsureStyledTo(pdoc->LineStart(pdoc->SciLineFromPosition(position) + 1));
		// Styling can notify the container before measurement starts.
		position = pdoc->MovePositionOutsideChar(std::clamp(position, Sci::Position{0}, pdoc->Length()), -1, false);
		RefreshStyleData();
		AutoSurface surface(this);
		const auto line = pdoc->SciLineFromPosition(position);
		const auto lineStart = pdoc->LineStart(line);
		int queryWidth = LineLayout::wrapWidthInfinite;
		if (Wrapping()) {
			const auto textArea = GetTextRectangle();
			queryWidth = static_cast<int>(textArea.Width());
		}
		// Wrapping normally catches up during paint/idle. A synchronous UIA
		// query must use the current geometry without publishing new layout
		// heights into a cache whose display-row map still describes the old size.
		auto layout = queryWidth != wrapWidth || wrapPending.NeedsWrap()
			? std::make_shared<LineLayout>(line, static_cast<int>(pdoc->LineStart(line + 1) - lineStart))
			: view.RetrieveLineLayout(line, *this);
		if (!surface || !layout)
			return Range(lineStart, pdoc->LineStart(line + 1));
		view.LayoutLine(*this, surface, vs, layout.get(), queryWidth);
		const auto subLine = layout->SubLineFromPosition(static_cast<int>(position - lineStart), PointEnd::start);
		auto range = layout->SubLineRange(subLine, LineLayout::Scope::includeEnd);
		range.start += lineStart;
		range.end = subLine == layout->lines - 1 ? pdoc->LineStart(line + 1) : range.end + lineStart;
		return range;
	}

	uint64_t ScintillaWinUI::DocumentSequence() const noexcept { return _journal ? _journal->Sequence() : _documentSequence; }
	bool ScintillaWinUI::HasJournal() const noexcept { return static_cast<bool>(_journal); }
	std::shared_ptr<WinUIEditor::NativeJournalFile> ScintillaWinUI::ActiveJournalFile() const noexcept { return _journal ? _journal->File() : nullptr; }
	void ScintillaWinUI::StartJournal(std::shared_ptr<WinUIEditor::NativeJournalFile> file, uint64_t sequence, bool rotate)
	{
		if (!file || (rotate ? !_journal || DocumentSequence() != sequence : static_cast<bool>(_journal)) ||
			pdoc->ModificationInProgress() || pdoc->UndoSequenceDepth() != 0) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		_retiringJournals.erase(std::remove_if(_retiringJournals.begin(), _retiringJournals.end(),
			[](auto const &value) { return value->IsStopped(); }), _retiringJournals.end());
		// Reserve the prior writer and one future Stop before publication.
		_retiringJournals.reserve(_retiringJournals.size() + 2);
		if (_journal && _journal->PreparingReplacement()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		auto next = std::make_shared<WinUIEditor::NativeDocumentJournal>(*pdoc, std::move(file), sequence);
		if (_journal) _retiringJournals.push_back(_journal->File());
		_journal = std::move(next);
		pdoc->eolMode = EndOfLine::Cr;
		_documentSequence = sequence;
	}
	WinUIEditor::JournalPrefix ScintillaWinUI::AcquireJournalPrefix()
	{
		if (!_journal) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		return _journal->Capture();
	}
	void ScintillaWinUI::StopJournals() noexcept
	{
		auto preparingFile = _journal && _journal->PreparingReplacement() ? _journal->File() : nullptr;
		if (_journal)
		{
			_journal->RequestStop();
			_documentSequence = _journal->Sequence();
			_retiringJournals.push_back(_journal->File());
			_journal.reset();
		}
		for (auto const &file : _retiringJournals) if (file != preparingFile) file->Stop();
	}
	std::vector<std::shared_ptr<WinUIEditor::NativeJournalFile>> ScintillaWinUI::StopJournal()
	{
		if (_journal && _journal->PreparingReplacement()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		StopJournals();
		// Overlapping stops join writers already detached by another operation.
		return _retiringJournals;
	}

	void ScintillaWinUI::ReleaseReadLease() noexcept
	{
		// Acquisitions belong to the UI apartment, but several outstanding
		// leases may retire concurrently after that apartment disconnects.
		auto leases = _readLeases.load(std::memory_order_relaxed);
		while (leases != 0 && !_readLeases.compare_exchange_weak(leases, leases - 1,
			std::memory_order_acq_rel, std::memory_order_relaxed)) {}
		if (leases == 1)
		{
			pdoc->SetReadLease(false);
			pdoc->SetReadOnly(_readOnlyBeforeLease);
		}
	}

	void ScintillaWinUI::ReplaceDocumentWithUndo(Document &replacement, int32_t undoToken)
	{
		if (_readLeases || pdoc->IsReadOnly()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (undoToken && pdoc->LengthNoExcept() == 0 && replacement.LengthNoExcept() == 0)
			throw winrt::hresult_invalid_argument();
		pdoc->PrepareWholeDocumentReplacement(replacement, undoToken);
		const auto previousLines = pdoc->LinesTotal();
		auto preparedContraction = ContractionStateCreate(pdoc->IsLarge());
		preparedContraction->InsertLines(0, previousLines - 1);
		PublishPreparedReplacement(replacement, nullptr, std::move(preparedContraction));
	}

	Document &ScintillaWinUI::DocumentForSaveSnapshot() const
	{
		if (pdoc->ModificationInProgress()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		return *pdoc;
	}

	const Document &ScintillaWinUI::LeasedDocument() const
	{
		if (!_readLeases) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		return *pdoc;
	}

	std::shared_ptr<WinUIEditor::NativeDocumentJournal> ScintillaWinUI::PrepareJournalReplacement()
	{
		if (_readLeases != 1) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (_journal) _journal->BeginReplacement();
		return _journal;
	}

	void ScintillaWinUI::PublishPreparedReplacement(Document &replacement, const char *previousText,
		std::unique_ptr<IContractionState> preparedContraction, bool leased)
	{
		CancelSmoothScroll();
		if (leased ? _readLeases != 1 || _readOnlyBeforeLease : _readLeases || pdoc->IsReadOnly())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		// Keep the candidate read-only through notifications and journal
		// terminalization. The owning lease restores its prior admission state.
		if (leased) replacement.SetReadOnly(true);
		auto previousSelection = sel;
		const auto previousTopLine = topLine;
		const auto previousVerticalOffset = verticalOffset;
		const auto previousTopPosition = posTopLine;
		const auto previousXOffset = xOffset;
		const auto previousHorizontalViewport = _horizontalViewport;
		const auto previousScrollWidth = scrollWidth;
		const auto previousMaximumLineWidth = view.lineWidthMaxSeen;
		const auto previousWrapPending = wrapPending;
		const auto previousScrollAfterWrap = scrollToAfterWrap;
		pcs.swap(preparedContraction);
		try
		{
			pdoc->ReplaceWithPreparedDocument(replacement, previousText);
		}
		catch (...)
		{
			// Publication failure never leaves a partially deleted document.
			pcs.swap(preparedContraction);
			sel = std::move(previousSelection);
			topLine = previousTopLine;
			verticalOffset = previousVerticalOffset;
			posTopLine = previousTopPosition;
			xOffset = previousXOffset;
			_horizontalViewport = previousHorizontalViewport;
			scrollWidth = previousScrollWidth;
			view.lineWidthMaxSeen = previousMaximumLineWidth;
			wrapPending = previousWrapPending;
			scrollToAfterWrap = previousScrollAfterWrap;
			view.llc.Deallocate();
			// Refresh restored layout without replacing the publication failure
			// with a secondary dispatcher/allocation error during cleanup.
			try { InvalidateTrackedScrollWidth(); NeedWrapping(); SetScrollBars(); Redraw(); } catch (...) {}
			throw;
		}
		// Logical publication has completed. Presentation failures cannot turn
		// committed content into a reported rejected/canceled transaction.
		lastXChosen.reset();
		_viewportRestore.reset();
		_displayViewport.reset();
		_horizontalViewport.reset();
		try
		{
			view.llc.Deallocate();
			view.ClearAllTabstops();
			SetEmptySelection(0);
			NeedWrapping();
			ResetTrackedScrollWidth();
			SetScrollBars();
			Redraw();
		}
		catch (...) { errorStatus = Status::Failure; }
	}

	CallTipCallback::CallTipCallback(std::shared_ptr<WinUIEditor::Wrapper> const &wrapper, winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> const &scintilla)
	{
		_wrapper = wrapper;
		_scintilla = scintilla;
	}

	IFACEMETHODIMP CallTipCallback::UpdatesNeeded()
	{
		ULONG drawingBoundsCount = 0;
		HRESULT hr = _wrapper->VsisNative()->GetUpdateRectCount(&drawingBoundsCount);
		if (FAILED(hr))
			return hr;

		std::unique_ptr<RECT[]> drawingBounds{ std::make_unique<RECT[]>(drawingBoundsCount) };
		hr = _wrapper->VsisNative()->GetUpdateRects(drawingBounds.get(), drawingBoundsCount);
		if (FAILED(hr))
			return hr;

		// This code doesn't try to coalesce multiple drawing bounds into one. Although that
		// extra process will reduce the number of draw calls, it requires the virtual surface
		// image source to manage non-uniform tile size, which requires it to make extra copy
		// operations to the compositor. By using the drawing bounds it directly returns, which are
		// of non-overlapping uniform tile size, the compositor is able to use these tiles directly,
		// which can greatly reduce the amount of memory needed by the virtual surface image source.
		// It will result in more draw calls though, but Direct2D will be able to accommodate that
		// without significant impact on presentation frame rate.
		for (ULONG i = 0; i < drawingBoundsCount; i++)
		{
			DrawBit(drawingBounds[i]);
		}

		return hr;
	}

	void CallTipCallback::DrawBit(RECT const &drawingBounds)
	{
		const auto &sisNativeWithD2D{ _wrapper->SisNativeWithD2D() };

		winrt::com_ptr<IDXGISurface> surface;
		POINT surfaceOffset = { 0 };

		//Provide a pointer to IDXGISurface object to ISurfaceImageSourceNative::BeginDraw, and
		//draw into that surface using DirectX. Only the area specified for update in the
		//updateRect parameter is drawn.
		//
		//This method returns the point (x,y) offset of the updated target rectangle in the offset
		//parameter. You use this offset to determine where to draw into inside the IDXGISurface.
		HRESULT beginDrawHR = sisNativeWithD2D->BeginDraw(drawingBounds, __uuidof(::IDXGISurface), surface.put_void(), &surfaceOffset);
		if (beginDrawHR == DXGI_ERROR_DEVICE_REMOVED || beginDrawHR == DXGI_ERROR_DEVICE_RESET || beginDrawHR == E_SURFACE_CONTENTS_LOST)
		{
			// For surface lost:
			// Handles what seems to be a XAML-specific issue https://github.com/Microsoft/Win2D/blob/master/winrt/lib/xaml/CanvasControl.cpp#L199
			// Always reproducible by disabling GPU in Device Manager
			// Sometimes reproducible by launching with debugger attached and switching virtual desktops (wait a few seconds before switching)
			// Sometimes reproducible by minimize and restoring repeatedly
			// See https://github.com/Microsoft/Win2D/issues/584
			// https://learn.microsoft.com/en-us/windows/uwp/gaming/directx-and-xaml-interop
			// That says you do not need to re-create the devices when E_SURFACE_CONTENTS_LOST but in testing it seems necessary
			// https://learn.microsoft.com/en-us/windows/uwp/gaming/handling-device-lost-scenarios

			_wrapper->CreateGraphicsDevices(true);
			//InvalidateStyleRedraw(); // just Redraw() does not work
		}
		else
		{
			const auto &d2dDeviceContext{ _wrapper->D2dDeviceContext() };

			winrt::com_ptr<ID2D1Bitmap1> bitmap;
			// surface can be null if E_FAIL (got while debugging)
			// Todo: handle general fail case for above
			HRESULT hrBitMap = d2dDeviceContext->CreateBitmapFromDxgiSurface(
				surface.get(), nullptr, bitmap.put());
			if (FAILED(hrBitMap))
			{
				winrt::throw_hresult(hrBitMap);
			}
			d2dDeviceContext->BeginDraw();
			d2dDeviceContext->SetTarget(bitmap.get());

			surfaceOffset.x -= drawingBounds.left;
			surfaceOffset.y -= drawingBounds.top;
			const auto offsetX = static_cast<float>(surfaceOffset.x);
			const auto offsetY = static_cast<float>(surfaceOffset.y);

			d2dDeviceContext->SetTransform(D2D1::Matrix3x2F::Translation(offsetX, offsetY));

			// Constrain the drawing only to the designated portion of the surface
			d2dDeviceContext->PushAxisAlignedClip(
				D2D1::RectF(
					static_cast<float>(drawingBounds.left), static_cast<float>(drawingBounds.top),
					static_cast<float>(drawingBounds.right), static_cast<float>(drawingBounds.bottom)
				),
				D2D1_ANTIALIAS_MODE_ALIASED
			);

			auto surf{ Scintilla::Internal::Surface::Allocate(Technology::DirectWrite) };
			surf->Init(d2dDeviceContext.get(), _wrapper.get());
			//surf->SetUnicodeMode(true); // Todo: Figure out what to make this
			//surf->SetDBCSMode(0);  // Todo: Figure out what to make this
			surf->SetMode(SurfaceMode{ 65001, false }); // Todo: Ensure these values are good
			//rcPaint = Scintilla::Internal::PRectangle(drawingBounds.left, drawingBounds.top, drawingBounds.right, drawingBounds.bottom);
			//Paint(surf.get(), rcPaint);
			_scintilla->ct.PaintCT(surf.get());

			surf->Release();

			d2dDeviceContext->EndDraw();
		}

		sisNativeWithD2D->EndDraw();
	}
}
