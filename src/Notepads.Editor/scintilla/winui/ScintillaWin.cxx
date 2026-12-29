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
#include "RegexText.h"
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
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
#include <functional>
#include <winrt/Windows.Globalization.h>
#endif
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
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
#include <UIAutomationCore.h>
#include <UIAutomationCoreApi.h>
#endif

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
#pragma comment(linker, "/export:NotepadsEditorLastSelectionRight=_NotepadsEditorLastSelectionRight")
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
		bool pending = false;
		const bool equal = reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->CompareBackgroundGeometry(line, pending);
		return equal ? ERROR_SUCCESS : pending ? ERROR_IO_PENDING : ERROR_INVALID_DATA;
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
extern "C" NOTEPADS_EDITOR_TRACE_EXPORT double __cdecl NotepadsEditorLastSelectionRight(
	uint64_t editor, int64_t line) noexcept
{
	return editor ? reinterpret_cast<Scintilla::Internal::ScintillaWinUI *>(editor)->LastSelectionRight(line) : -1;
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

	// Raw COM callbacks do not have C++/WinRT's generated exception fence.
	// Keep translation at the owning ABI entry point; internal edits may throw.
	template <typename Action>
	HRESULT TextStoreBoundary(Action &&action) noexcept
	{
		try { return action(); }
		catch (...) { return winrt::to_hresult(); }
	}
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	uint32_t ScintillaWinUI::PendingLeadingLayouts() const noexcept {
		uint32_t pending = view.llc.HasDiscardedLeadingLayouts() ? 1U : 0U;
		for (const auto &entry : view.llc.VisibleLayouts())
			if (entry.second && entry.second->leadingLayout) ++pending;
		return pending;
	}
	bool ScintillaWinUI::CompareBackgroundGeometry(int64_t line, bool &pending) {
		if (line < 0 || line >= pdoc->LinesTotal()) return false;
		RefreshStyleData();
		auto current = view.RetrieveLineLayout(line, *this);
		if (!current || current->leadingLayout || current->validity != LineLayout::ValidLevel::lines) {
			pending = true;
			return false;
		}
		if (current->PositionsCapacity() < static_cast<size_t>(current->maxLineLength) + 2) return false;
		AutoSurface surface(this);
		LineLayout reference(line, static_cast<int>(pdoc->LineStart(line + 1) - pdoc->LineStart(line)));
		view.LayoutLine(*this, surface, vs, &reference, wrapWidth);
		if (current->numCharsInLine != reference.numCharsInLine) return false;
		if (current->paragraph) {
			if (!reference.paragraph ||
				current->paragraph->WidthIncludingPadding() != reference.paragraph->WidthIncludingPadding()) return false;
			// For a paragraph, caret and hit testing use the shaped geometry,
			// not the companion array of logical, unreordered positions.
			const size_t length = reference.paragraph->Length();
			for (const auto offset : {size_t{0}, std::min<size_t>(1, length), length / 4, length / 2, length - (length != 0), length}) {
				for (const bool trailing : {false, true}) {
					const auto a = current->paragraph->CaretPoint({offset, trailing});
					const auto b = reference.paragraph->CaretPoint({offset, trailing});
					if (a.x != b.x || a.y != b.y || a.height != b.height ||
						current->paragraph->HitTest(a.x, a.y) != reference.paragraph->HitTest(b.x, b.y)) return false;
				}
			}
			return true;
		}
		if (reference.paragraph) return false;
		for (int byte = 0; byte <= reference.numCharsInLine; ++byte)
			if (current->GetPosition(byte) != reference.GetPosition(byte)) return false;
		return true;
	}
	uint32_t ScintillaWinUI::ReferenceLineWidth(int64_t line) {
		if (line < 0 || line >= pdoc->LinesTotal()) winrt::throw_hresult(E_INVALIDARG);
		RefreshStyleData();
		AutoSurface surface(this);
		if (!surface) winrt::throw_hresult(E_FAIL);
		// A new LineLayout alone would still consult and populate the
		// live view's retained caret widths and paragraph plans.
		EditView independent;
		independent.posCache->SetSize(0);
		LineLayout reference(line, static_cast<int>(pdoc->LineStart(line + 1) - pdoc->LineStart(line)));
		independent.LayoutLine(*this, surface, vs, &reference, wrapWidth);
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
	double ScintillaWinUI::LastSelectionRight(int64_t line) const noexcept {
		const auto &layouts = view.llc.VisibleLayouts();
		const auto found = layouts.find(line);
		if (found == layouts.end() || !found->second) return -1;
		const auto &layout = *found->second;
		if (layout.leadingLayout)
			return layout.leadingLayout->preview ? layout.leadingLayout->preview->diagnosticSelectionRight : -1;
		return layout.diagnosticSelectionRight;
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
			(view.llc.HasDiscardedLeadingLayouts() ? 256U : 0U) | (_layoutTimer.IsEnabled() ? 512U : 0U) |
			(wrapPending.NeedsWrap() ? 1024U : 0U);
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
	if (codePage == CP_UTF8 || Scintilla::Internal::IsDBCSCodePage(codePage))
	{
		const auto units = Scintilla::Internal::TextStoreConversions::CountDocumentUnits(codePage, sv);
		if (units > INT_MAX || (lpWideCharStr && (cchWideChar < 0 || static_cast<size_t>(cchWideChar) < units))) return 0;
		if (lpWideCharStr && !Scintilla::Internal::TextStoreConversions::WriteDocumentUtf16(codePage, sv, lpWideCharStr)) return 0;
		return static_cast<int>(units);
	}
	if (sv.size() > INT_MAX || cchWideChar > INT_MAX) return 0;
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
	if (codePage == CP_UTF8 || Scintilla::Internal::IsDBCSCodePage(codePage))
	{
		std::wstring result(Scintilla::Internal::TextStoreConversions::CountDocumentUnits(codePage, sv), L'\0');
		if (!Scintilla::Internal::TextStoreConversions::WriteDocumentUtf16(codePage, sv, result.data())) winrt::throw_hresult(E_FAIL);
		return result;
	}
	if (sv.size() > INT_MAX) throw std::length_error("A legacy text conversion exceeds the Windows buffer limit.");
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
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	// Fault callbacks use the real queue dispatcher without synthesizing an
	// input event or publishing a WinRT testing API in the product component.
	constexpr uint8_t TextStoreQueueProbeMessageId = 255;
	class TextStoreQueueProbeMessage final : public IMessage
	{
		std::function<void()> _callback;
	public:
		explicit TextStoreQueueProbeMessage(std::function<void()> callback) : _callback(std::move(callback)) {}
		uint8_t Type() const override { return TextStoreQueueProbeMessageId; }
		void Run() { _callback(); }
	};

	// Fixed 32-bit header and inline buffers; no ABI pointers inside the payload.
	struct TextStoreReadProbe
	{
		uint32_t magic, mode;
		LONG start, end;
		ULONG plainCapacity, runCapacity, nullPointers;
		HRESULT status;
		ULONG plainCount, runCount;
		LONG next;
		ULONG reserved;
		WCHAR text[1026];
		TS_RUNINFO runs[35];
	};
	static_assert(sizeof(TextStoreReadProbe) == 2380);

	struct TextStoreProbeSink : winrt::implements<TextStoreProbeSink, ITextStoreACPSink>
	{
		std::function<HRESULT(DWORD)> granted;
		std::function<void(const TS_TEXTCHANGE &)> changed;
		std::function<void()> selected;
		IFACEMETHODIMP OnTextChange(DWORD, const TS_TEXTCHANGE *change) override { if (changed) changed(*change); return S_OK; }
		IFACEMETHODIMP OnSelectionChange() override { if (selected) selected(); return S_OK; }
		IFACEMETHODIMP OnLayoutChange(TsLayoutCode, TsViewCookie) override { return S_OK; }
		IFACEMETHODIMP OnStatusChange(DWORD) override { return S_OK; }
		IFACEMETHODIMP OnAttrsChange(LONG, LONG, ULONG, const TS_ATTRID *) override { return S_OK; }
		IFACEMETHODIMP OnLockGranted(DWORD flags) override { return granted(flags); }
		IFACEMETHODIMP OnStartEditTransaction() override { return S_OK; }
		IFACEMETHODIMP OnEndEditTransaction() override { return S_OK; }
	};

	struct TextStoreDeferredProbe
	{
		winrt::com_ptr<ITextStoreACPSink> previousSink;
		winrt::com_ptr<IUnknown> previousIdentity;
		DWORD previousMask{};
		bool previousCore{}, accepted{}, hold{}, retryHold{}, reentrantPause{}, checkingSync{};
		bool previousFocus{}, previousTrackWidth{}, visualPausePreserved{true}, editVerified{};
		HRESULT writeStatus{E_PENDING};
		TS_TEXTCHANGE writeChange{};
		int previousCaretPeriod{};
		unsigned visualAttempts{};
		unsigned indirectVisualAttempts{};
		bool centralWidenAttempted{};
		Status previousStatus{};
		int readGrants{}, writeGrants{}, expectedReads{1}, failures{};
	};
	struct TextStoreReadonlyProbe
	{
		winrt::com_ptr<ITextStoreACPSink> previousSink;
		winrt::com_ptr<IUnknown> previousIdentity;
		std::function<LRESULT(winrt::Windows::Foundation::IInspectable const &, UINT, WPARAM, LPARAM)> previousCallback;
		DWORD previousMask{};
		bool previousCore{}, previousReadonly{}, previousNotify{};
		int grants{}, queued{}, readonlyAttempts{};
		bool grantOutsideRequest{}, writeRejected{};
		uint64_t revision{};
		std::wstring text;
	};
	// A valid COM identity that deliberately does not expose a text-store sink.
	struct TextStoreProbeIdentity : IUnknown
	{
		ULONG references{1};
		IFACEMETHODIMP QueryInterface(REFIID id, void **value) override
		{
			if (!value) return E_POINTER;
			*value = nullptr;
			if (id != IID_IUnknown) return E_NOINTERFACE;
			*value = static_cast<IUnknown *>(this); AddRef(); return S_OK;
		}
		ULONG STDMETHODCALLTYPE AddRef() override { return ++references; }
		ULONG STDMETHODCALLTYPE Release() override { return --references; }
	};

	namespace TextStoreProbe
	{
		using namespace winrt::Windows::UI::Text::Core;
		struct SelectionUpdate : winrt::implements<SelectionUpdate, ICoreTextSelectionUpdatingEventArgs>
		{
			CoreTextRange selection{};
			CoreTextSelectionUpdatingResult result{};
			CoreTextRange Selection() const { return selection; }
			CoreTextSelectionUpdatingResult Result() const { return result; }
			void Result(CoreTextSelectionUpdatingResult value) { result = value; }
			bool IsCanceled() const { return false; }
			winrt::Windows::Foundation::Deferral GetDeferral() const { return nullptr; }
		};
		struct TextUpdate : winrt::implements<TextUpdate, ICoreTextTextUpdatingEventArgs>
		{
			CoreTextRange range{}, selection{};
			winrt::hstring text;
			CoreTextTextUpdatingResult result{};
			CoreTextRange Range() const { return range; }
			CoreTextRange NewSelection() const { return selection; }
			winrt::hstring Text() const { return text; }
			winrt::Windows::Globalization::Language InputLanguage() const { return nullptr; }
			CoreTextTextUpdatingResult Result() const { return result; }
			void Result(CoreTextTextUpdatingResult value) { result = value; }
			bool IsCanceled() const { return false; }
			winrt::Windows::Foundation::Deferral GetDeferral() const { return nullptr; }
		};
		struct EditContext : winrt::implements<EditContext, ICoreTextEditContext>
		{
			std::function<void(CoreTextRange, int32_t, CoreTextRange)> changed;
			std::function<void(CoreTextRange)> selected;
			winrt::hstring Name() const { return {}; }
			void Name(winrt::hstring const &) {}
			CoreTextInputScope InputScope() const { return static_cast<CoreTextInputScope>(0); }
			void InputScope(CoreTextInputScope) {}
			bool IsReadOnly() const { return false; }
			void IsReadOnly(bool) {}
			CoreTextInputPaneDisplayPolicy InputPaneDisplayPolicy() const { return static_cast<CoreTextInputPaneDisplayPolicy>(0); }
			void InputPaneDisplayPolicy(CoreTextInputPaneDisplayPolicy) {}
			template <typename T> winrt::event_token TextRequested(T const &) { return {}; }
			template <typename T> winrt::event_token SelectionRequested(T const &) { return {}; }
			template <typename T> winrt::event_token LayoutRequested(T const &) { return {}; }
			template <typename T> winrt::event_token TextUpdating(T const &) { return {}; }
			template <typename T> winrt::event_token SelectionUpdating(T const &) { return {}; }
			template <typename T> winrt::event_token FormatUpdating(T const &) { return {}; }
			template <typename T> winrt::event_token CompositionStarted(T const &) { return {}; }
			template <typename T> winrt::event_token CompositionCompleted(T const &) { return {}; }
			template <typename T> winrt::event_token FocusRemoved(T const &) { return {}; }
			void NotifyFocusEnter() {}
			void NotifyFocusLeave() {}
			void NotifyTextChanged(CoreTextRange range, int32_t length, CoreTextRange selection) { if (changed) changed(range, length, selection); }
			void NotifySelectionChanged(CoreTextRange range) { if (selected) selected(range); }
			int layoutNotices = 0;
			void NotifyLayoutChanged() { ++layoutNotices; }
		};
	}
#endif
	class NotifyMessage
		: public IMessage
	{
	private:
		uptr_t _wParam;
		NotificationData _notificationData;
		bool _notifyTsf;
		TextStoreConversions::DocumentTextChange _textChange;
		std::string _text;

	public:
		NotifyMessage(uptr_t wParam, NotificationData notificationData, bool notifyTsf, TextStoreConversions::DocumentTextChange textChange)
		{
			_wParam = wParam;
			_notificationData = notificationData;
			_notifyTsf = notifyTsf;
			_textChange = textChange;
			if (_notificationData.text)
			{
				// Scintilla's completion/URI payloads are NUL terminated; only
				// modification notifications carry an explicit byte length.
				const auto code = _notificationData.nmhdr.code;
				const bool terminated = code == Notification::AutoCSelection || code == Notification::UserListSelection ||
					code == Notification::AutoCSelectionChange || code == Notification::AutoCCompleted || code == Notification::URIDropped;
				_text = { _notificationData.text, terminated ? std::strlen(_notificationData.text) : static_cast<size_t>(_notificationData.length) };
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

		TextStoreConversions::DocumentTextChange TextChange() const noexcept { return _textChange; }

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
			_inputLanguageChangedRevoker = manager.InputLanguageChanged(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnInputLanguageChanged });
			_editContext = manager.CreateEditContext();
			_editContext.InputScope(winrt::Windows::UI::Text::Core::CoreTextInputScope::Text); // Todo: make sure this is needed. Update: Unset value is 0, Default
			_textRequestedRevoker = _editContext.TextRequested(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnTextRequested });
			_selectionRequestedRevoker = _editContext.SelectionRequested(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnSelectionRequested });
			_focusRemovedRevoker = _editContext.FocusRemoved(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnFocusRemoved });
			_textUpdatingRevoker = _editContext.TextUpdating(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnTextUpdating });
			_selectionUpdatingRevoker = _editContext.SelectionUpdating(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnSelectionUpdating });
			_formatUpdatingRevoker = _editContext.FormatUpdating(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnFormatUpdating });
			_layoutRequestedRevoker = _editContext.LayoutRequested(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnLayoutRequested });
			_compositionStartedRevoker = _editContext.CompositionStarted(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnCompositionStarted });
			_compositionCompletedRevoker = _editContext.CompositionCompleted(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnCompositionCompleted });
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

		_caretTickRevoker = _caretTimer.Tick(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnCaretTimerTick });
		_scrollTickRevoker = _scrollTimer.Tick(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnScrollTimerTick });
		_widenTickRevoker = _widenTimer.Tick(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnWidenTimerTick });
		_dwellTickRevoker = _dwellTimer.Tick(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnDwellTimerTick });
		_idleTimer.Interval(std::chrono::milliseconds(16));
		_idleTickRevoker = _idleTimer.Tick(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnIdleTimerTick });
		_layoutTimer.Interval(std::chrono::milliseconds(16));
		_layoutTickRevoker = _layoutTimer.Tick(winrt::auto_revoke, { get_weak(), &ScintillaWinUI::OnLayoutTimerTick });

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

	struct ScintillaWinUI::TextInputNotification
	{
		ScintillaWinUI &owner;
		TextInputNotification *previous{};
		Document *document;
		uint64_t attachment, sinkGeneration;
		winrt::com_ptr<ITextStoreACPSink> sink;
		winrt::Windows::UI::Text::Core::CoreTextEditContext context;
		TS_TEXTCHANGE change{};
		Sci::Position lastPosition{};
		LONG lastAcp{};
		LONG lastStart{};
		bool previousNotify{}, active{}, changed{}, valid{true}, publish;
		explicit TextInputNotification(ScintillaWinUI &owner_, bool publish_ = true)
			: owner(owner_), document(owner.pdoc), attachment(owner._documentAttachmentGeneration),
			sinkGeneration(owner._textStoreSinkGeneration), sink(owner._tfTextStoreACPSink),
			context(owner._tsfCore ? owner._editContext : nullptr), publish(publish_)
		{
			previous = std::exchange(owner._textInputNotification, this);
			previousNotify = std::exchange(owner._shouldNotifyTsf, false);
			active = true;
		}
		TextInputNotification(const TextInputNotification &) = delete;
		TextInputNotification &operator=(const TextInputNotification &) = delete;
		~TextInputNotification() noexcept
		{
			try { Finish(); }
			catch (...) { owner.errorStatus = Status::Failure; }
		}
		// Replace-all already owns an exclusive transaction. Publish one
		// text-store change after success, never a prefix which can roll back.
		// The maintained UTF-16 sentinel bounds this even on a giant line.
		std::array<LONG, 2> *outside{};
		bool batch{}, deferSelection{}, selectionPending{};
		bool rectangularPreeditRanges{};
		void BeginBatch()
		{
			batch = true;
			valid = TextStoreConversions::TryAcp(owner.DocPositionToAcp(document->Length()), change.acpOldEnd);
			lastPosition = -1;
		}
		void CommitBatch() noexcept
		{
			if (owner._idleFinalized || owner.pdoc != document) return;
			try {
				changed = valid && TextStoreConversions::TryAcp(owner.DocPositionToAcp(document->Length()), change.acpNewEnd);
			} catch (...) { owner.errorStatus = Status::Failure; }
		}
		template <typename Edit>
		void RunBatch(Edit edit)
		{
			const auto revision = owner._documentRevision;
			BeginBatch();
			try { edit(); }
			catch (...) {
				// Undo or a join may have applied some edits before failing.
				if (owner._documentRevision != revision) CommitBatch();
				throw;
			}
			if (owner._documentRevision != revision) CommitBatch();
		}
		void Record(const TextStoreConversions::DocumentTextChange &next, Sci::Position position) noexcept
		{
			if (batch) return;
			valid &= next.valid;
			if (outside && valid) {
				// Follow the original text through the actual sequence of
				// row deletions and insertions, regardless of caret order.
				// Keep a nonempty selection's far edge on the left of
				// an insertion exactly at that edge. Never split a caret.
				const bool nonempty = (*outside)[0] != (*outside)[1];
				for (auto &point : *outside) {
					if (point < next.change.acpStart) continue;
					if (nonempty && &point == &outside->back() && point == next.change.acpStart &&
						point == next.change.acpOldEnd) continue;
					if (!TextStoreConversions::TryAcpAdd(next.change.acpNewEnd,
						std::max<LONG>(0, point - next.change.acpOldEnd), point)) point = -2;
				}
			}
			if (valid)
			{
				if (changed) valid = TextStoreConversions::TryComposeTextChanges(change, next.change, change);
				else change = next.change;
			}
			changed = true;
			lastPosition = position;
			lastAcp = next.editEnd;
			lastStart = next.change.acpStart;
		}
		void Finish()
		{
			if (!std::exchange(active, false)) return;
			owner._textInputNotification = previous;
			owner._shouldNotifyTsf = previousNotify;
			if (!publish || !previousNotify || !changed || !valid || owner._idleFinalized ||
				document != owner.pdoc || attachment != owner._documentAttachmentGeneration) return;
			NOTEPADS_EDITOR_TRACE(notify, InputNotify);
			if (context && owner._tsfCore && context == owner._editContext)
			{
				const auto start = owner.SelectionStart().Position();
				const auto end = owner.SelectionEnd().Position();
				LONG first = lastAcp, last = lastAcp;
				// Ordinary typing ends at the last actual insertion endpoint. Reuse
				// its counted ACP instead of rescanning a long line for the caret.
				if (start != lastPosition || end != lastPosition) {
					const auto startAcp = owner.DocPositionToAcp(start);
					if (!TextStoreConversions::TryAcpRange(startAcp, start == end ? startAcp : owner.DocPositionToAcp(end), first, last)) return;
				}
				context.NotifyTextChanged({change.acpStart, change.acpOldEnd}, change.acpNewEnd - change.acpStart, {first, last});
			}
			else if (!context && owner._lock == NONE && sink && sink == owner._tfTextStoreACPSink &&
				sinkGeneration == owner._textStoreSinkGeneration)
			{
				if (owner._textStoreSinkMask & TS_AS_TEXT_CHANGE) sink->OnTextChange(0, &change);
				// OnTextChange can synchronously detach the document or sink.
				if (selectionPending && !owner._idleFinalized && owner._lock == NONE &&
					document == owner.pdoc && attachment == owner._documentAttachmentGeneration &&
					!owner._tsfCore && sink == owner._tfTextStoreACPSink &&
					sinkGeneration == owner._textStoreSinkGeneration && (owner._textStoreSinkMask & TS_AS_SEL_CHANGE))
					sink->OnSelectionChange();
			}
		}
	};

	// Large undo groups replay one delete/insert per match. Recomputing
	// every notification's ACP from a long line start is quadratic. Keep
	// individual Scintilla events, but send the input service one update.
	void ScintillaWinUI::ReplayHistory(bool redo)
	{
		const auto replay = [&] {
			if (redo) ScintillaBase::Redo();
			else ScintillaBase::Undo();
		};
		if (!_shouldNotifyTsf || _textInputNotification || _lock != NONE ||
			!(_tsfCore || (_tfTextStoreACPSink && (_textStoreSinkMask & TS_AS_TEXT_CHANGE))) ||
			!IsUnicodeMode())
			return replay();
		const bool large = pdoc->HistorySteps(redo) > 8;

		TextInputNotification notification(*this);
		// Short groups need ordered selection delivery, but can still
		// compose the exact affected ACP span from the individual edits.
		if (!large) {
			notification.deferSelection = true;
			return replay();
		}
		notification.RunBatch(replay);
	}

	void ScintillaWinUI::ProcessCharacterReceivedMessage(char16_t character)
	{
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
				if (lastHighSurrogateChar) {
					wcs[1] = wcs[0];
					wcs[0] = lastHighSurrogateChar;
					wclen = 2;
				} else wcs[0] = 0xfffd;
			}
			// A pending high half belongs only to the immediately following
			// low half, never to a later independent CharacterReceived event.
			lastHighSurrogateChar = 0;

			if (_tsfCore || _tfTextStoreACPSink)
			{
				TextInputNotification notification(*this);
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
				if (_textStoreFault == 9) winrt::throw_hresult(E_ABORT);
#endif
				AddWString(std::wstring_view(wcs, wclen), CharacterSource::DirectInput);
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
				if (_textStoreFault == 12) winrt::throw_hresult(E_ABORT);
#endif
				notification.Finish();
			}
			else
			{
				AddWString(std::wstring_view(wcs, wclen), CharacterSource::DirectInput);
			}
		}
		else lastHighSurrogateChar = 0;
	}

	// Todo: wParam might not make sense here
	void ScintillaWinUI::NotifyGroupCompleted(Document *document, void *userData) noexcept
	{
		// Peers have no publication call site of their own. Retire their
		// previous anchor here, once the replacement actually commits.
		if (document == pdoc && pendingReplacementHistory && document->ReplacementUndoStart() < 0)
			CancelReplacementRestore();
		__super::NotifyGroupCompleted(document, userData);
		if (_peerReplacementNotification && document->ReplacementUndoStart() < 0) {
			auto notification = std::move(_peerReplacementNotification);
			notification->selectionPending = true;
			notification->CommitBatch();
		}
	}

	void ScintillaWinUI::NotifyTransactionAborted(Document *document, void *userData) noexcept
	{
		const bool peer = document == pdoc && pendingReplacementHistory && !document->IsReplacementOwner(this);
		const auto attachment = _documentAttachmentGeneration;
		_peerReplacementNotification.reset(); // Never publish tentative deletions to TSF.
		__super::NotifyTransactionAborted(document, userData);
		// Save-point callbacks can detach this view. The publisher refreshes
		// only after its own catch block has restored the original line map.
		if (peer && !_idleFinalized && document == pdoc && attachment == _documentAttachmentGeneration)
			RefreshAfterReplacementRollback();
	}

	void ScintillaWinUI::NotifyModified(Document *document, DocModification modification, void *userData)
	{
		if (document == pdoc && document->ReplacementUndoStart() >= 0 && !document->IsReplacementOwner(this) &&
			!_peerReplacementNotification && FlagSet(modification.modificationType, ModificationFlags::BeforeInsert | ModificationFlags::BeforeDelete)) {
			// The publisher batches its own input notifications. Each other
			// view must likewise wait until commit, including on rollback.
			_peerReplacementNotification = std::make_unique<TextInputNotification>(*this);
			_peerReplacementNotification->BeginBatch();
		}
		const bool captureChange = (_textInputNotification && !_textInputNotification->batch) ||
			(_shouldNotifyTsf && (_tsfCore || (_tfTextStoreACPSink && (_textStoreSinkMask & TS_AS_TEXT_CHANGE))) &&
				(_lock == NONE || _fromNotifyQueue));
		if (FlagSet(modification.modificationType, ModificationFlags::BeforeInsert | ModificationFlags::BeforeDelete))
		{
			_pendingTextChange = {};
			_beforeTextChangeDocument = document;
			_beforeTextChangeAttachment = _documentAttachmentGeneration;
			_beforeTextChange = {};
			if (captureChange && document == pdoc && !document->InAtomicReplacement())
				_beforeTextChange = TextStoreConversions::DocumentTextChangeWindow::Capture(*document,
					modification.position, modification.length, FlagSet(modification.modificationType, ModificationFlags::BeforeInsert),
					[this](auto position) { return DocPositionToAcp(position); });
		}
		if (FlagSet(modification.modificationType, ModificationFlags::InsertText | ModificationFlags::DeleteText))
		{
			_regionalRun = {};
			const bool inserted = FlagSet(modification.modificationType, ModificationFlags::InsertText);
			_pendingTextChange = {};
			if (captureChange && document == pdoc && document->InAtomicReplacement() && modification.position == 0 && modification.text)
			{
				// Atomic publication swaps the complete document between its before
				// and after events; these owned whole-range payloads need no fringe.
				const auto units = TextStoreConversions::CountDocumentUnits(document->dbcsCodePage,
					{modification.text, static_cast<size_t>(modification.length)});
				_pendingTextChange.valid = TextStoreConversions::TryTextNotification(0, units, inserted, _pendingTextChange.change);
				_pendingTextChange.editEnd = _pendingTextChange.change.acpNewEnd;
			}
			else if (captureChange && document == pdoc && document == _beforeTextChangeDocument && _beforeTextChangeAttachment == _documentAttachmentGeneration)
				_pendingTextChange = _beforeTextChange.Resolve(*document, modification.position, modification.length, inserted);
			_beforeTextChange.valid = false;
			for (auto input = _textInputNotification; input; input = input->previous)
				if (input->document == document)
					input->Record(_pendingTextChange, modification.position + (inserted ? modification.length : 0));
		}
		if (FlagSet(modification.modificationType, ModificationFlags::InsertText | ModificationFlags::DeleteText))
		{
			CancelWrapReservation();
			CancelSmoothScroll();
			// An aborted edit must not discard a pending first-paint anchor.
			if (document->ReplacementUndoStart() < 0) CancelReplacementRestore();
			++_documentRevision;
			// Both synthetic events see the same final document. Scan on
			// insert, or on delete alone when the replacement is empty.
			if (_syntaxState && !(document->InAtomicReplacement() && document->Length() &&
				FlagSet(modification.modificationType, ModificationFlags::DeleteText)))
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
		__super::NotifyModified(document, modification, userData);
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (_failReplacementAfterDelete && document->ReplacementUndoStart() >= 0 &&
			FlagSet(modification.modificationType, ModificationFlags::DeleteText)) {
			_failReplacementAfterDelete = false;
			// A reentrant edit can open and close an empty group under the
			// read lease. Its completion must not commit the tentative delete.
			{ UndoGroup nested(document); }
			winrt::throw_hresult(E_FAIL);
		}
#endif
	}

	void ScintillaWinUI::ProcessNotifyMessage(uptr_t /*wParam*/, NotificationData const &notificationData, bool notifyTsf, TextStoreConversions::DocumentTextChange textChange)
	{
		if (_idleFinalized) return;
		// Batched history still delivers every public notification. The
		// outer transaction owns the TSF references and the combined change.
		if (!notifyTsf) {
			SendMessage(WM_NOTIFY, GetCtrlID(), reinterpret_cast<LPARAM>(&notificationData));
			return;
		}
		const auto sink = _tfTextStoreACPSink;
		const auto sinkGeneration = _textStoreSinkGeneration;
		const auto document = pdoc;
		const auto attachment = _documentAttachmentGeneration;
		const auto context = _tsfCore ? _editContext : nullptr;
		if (notificationData.nmhdr.code == Scintilla::Notification::UpdateUI && FlagSet(notificationData.updated, Update::Selection))
			ClaimSelection();

		const bool modified = notificationData.nmhdr.code == Notification::Modified;
		const bool textChanged = modified && FlagSet(notificationData.modificationType,
			ModificationFlags::InsertText | ModificationFlags::DeleteText);
		TS_TEXTCHANGE change{};
		LONG selectionStart = 0;
		LONG selectionEnd = 0;
		bool validTextChange = false;
		if ((_tsfCore || _tfTextStoreACPSink) && textChanged)
		{
			// This value was resolved at mutation time, before app callbacks or
			// later queued edits can change neighboring character boundaries.
			const bool inserted = FlagSet(notificationData.modificationType, ModificationFlags::InsertText);
			LONG documentEnd = 0;
			validTextChange = TextStoreConversions::TryAcp(DocPositionToAcp(pdoc->Length()), documentEnd) &&
				textChange.valid;
			change = textChange.change;
			// Typing has not yet moved the caret past inserted text, so report
			// the insertion end. A deletion delivered now has already moved the
			// selection, so report it: a host edit away from the caret must not
			// tell TSF that the caret moved to the edit. A queued deletion's
			// selection is stale by the time it is delivered.
			selectionStart = selectionEnd = textChange.editEnd;
			if (_tsfCore && !inserted && _lock == NONE)
			{
				// Backspace and Delete leave the caret at the deletion, which is
				// already counted; recounting a long line costs time per key.
				const auto start{ SelectionStart().Position() };
				const auto end{ SelectionEnd().Position() };
				if (start != notificationData.position)
					validTextChange = TextStoreConversions::TryAcp(DocPositionToAcp(start), selectionStart) && validTextChange;
				if (end == start) selectionEnd = selectionStart;
				else validTextChange = TextStoreConversions::TryAcp(DocPositionToAcp(end), selectionEnd) && validTextChange;
			}
		}

		SendMessage(WM_NOTIFY, GetCtrlID(), reinterpret_cast<LPARAM>(&notificationData));

		if (_idleFinalized || pdoc != document || attachment != _documentAttachmentGeneration ||
			(context ? (!_tsfCore || context != _editContext) : _tsfCore)) return;
		if (textChanged)
		{
			if (!validTextChange) return;
			if (context)
				context.NotifyTextChanged({ change.acpStart, change.acpOldEnd },
					change.acpNewEnd - change.acpStart, { selectionStart, selectionEnd });
			else if (sink && sink == _tfTextStoreACPSink && sinkGeneration == _textStoreSinkGeneration && (_textStoreSinkMask & TS_AS_TEXT_CHANGE))
			{
#ifdef EnableTsfDebugMessages
				DebugOut(L"OnTextChange, Start: %d, Old End: %d, New End: %d\n", change.acpStart, change.acpOldEnd, change.acpNewEnd);
#endif
				sink->OnTextChange(0, &change);
			}
		}
		else if (notificationData.nmhdr.code == Notification::UpdateUI)
		{
			if (context) context.NotifyLayoutChanged();
			else if (sink && sink == _tfTextStoreACPSink && sinkGeneration == _textStoreSinkGeneration && (_textStoreSinkMask & TS_AS_LAYOUT_CHANGE))
				sink->OnLayoutChange(TS_LC_CHANGE, 0);
		}
	}

	void ScintillaWinUI::ProcessMessage(std::unique_ptr<IMessage> const &message)
	{
		switch (message->Type())
		{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		case TextStoreQueueProbeMessageId:
			static_cast<TextStoreQueueProbeMessage *>(message.get())->Run();
			break;
#endif
		case NotifyMessageId:
		{
			const auto notifyMessage{ static_cast<NotifyMessage *>(message.get()) };
			ProcessNotifyMessage(notifyMessage->WParam(), notifyMessage->NotificationData(), notifyMessage->NotifyTsf(), notifyMessage->TextChange());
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
		using Key = winrt::Windows::System::VirtualKey;
		if (key >= Key::PageUp && key <= Key::Down) CancelReplacementRestore();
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
		if (_idleFinalized) return;
		// Called when IME Window closed
		// clear IME composition state.
		view.imeCaretBlockOverride = false;
		pdoc->TentativeUndo(); // Todo: IME undo support needs work
		if (!_idleSuspended && !_idleFinalized && _mainWrapper->IsDrawingVisible()) ShowCaretAtCurrentPosition();
	}

	void ScintillaWinUI::CharacterReceived(char16_t character)
	{
		if (_idleFinalized) return;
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
		return !_idleFinalized && ShouldDisplayPopup(Point{ point.X, point.Y });
	}

	bool ScintillaWinUI::IsActiveCallTip(WinUIEditor::Wrapper const *wrapper) const noexcept
	{
		return !_idleFinalized && wrapper && ct.inCallTipMode && ct.wCallTip.GetID() == wrapper &&
			_callTipWrapper.get() == wrapper && !_callTipWrapper->Retired();
	}

	void ScintillaWinUI::HandleCallTipClick(WinUIEditor::Wrapper const *wrapper, winrt::Windows::Foundation::Point const &point)
	{
		auto lifetime = get_strong();
		if (!IsActiveCallTip(wrapper)) return;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		++DiagnosticCallTipInputEntries;
#endif
		ct.MouseClick(Point{ point.X, point.Y });
		CallTipClick();
	}

	void ScintillaWinUI::HandleCallTipPointerMove(WinUIEditor::Wrapper const *wrapper, winrt::Windows::Foundation::Point const &point)
	{
		if (!IsActiveCallTip(wrapper)) return;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		++DiagnosticCallTipInputEntries;
#endif
		ct.MouseMove(Point{ point.X, point.Y });
	}

	void ScintillaWinUI::SetSyntaxLexer(winrt::hstring const &name, winrt::array_view<winrt::hstring const> keywords,
		winrt::array_view<winrt::hstring const> propertyNames, winrt::array_view<winrt::hstring const> propertyValues)
	{
		RequireLexerChange();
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
		// Preserve every requested work item and high-water mark. Inline
		// publication schedules the timer once when leaving the batch.
		if (!batchSingleLineRedraw) SetIdle(true);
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
		// A timer already queued during editing can beat XAML arrange.
		// Yield once only, even if a custom template never changes width.
		if (reservedWrapLine && !_layoutScrollBars.second && std::exchange(_deferWrapIdle, false)) return;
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
		if (_idleFinalized || !_mainWrapper->IsDrawingVisible()) return;
		const bool resumed = std::exchange(_idleSuspended, false);
		if (resumed && hasFocus) ShowCaretAtCurrentPosition();
		if (needIdleStyling || wrapPending.NeedsWrap() || workNeeded.items != WorkItems::none) SetIdle(true);
		if (view.HasPendingLeadingLayouts() || pendingWidthMeasure != WidthMeasure::none) QueueLeadingLayoutWork();
	}

	void ScintillaWinUI::StopTimers()
	{
		CancelSmoothScroll();
		RememberHiddenLeaseAnchor();
		view.CancelLeadingLayouts();
		view.llc.ClearVisibleLines();
		view.repaintLeadingLayouts = false;
		_redrawPendingLeadingLayouts = false;
		_idleSuspended = true;
		// Pending drags belong to this attachment, even if it is reloaded
		// before the other process finishes providing or accepting text.
		++_dragGeneration;
		// Accepted text-service work continues while visual/idle work is paused.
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

	void ScintillaWinUI::RememberHiddenLeaseAnchor() noexcept
	{
		if (!_readLeases || !Wrapping()) return;
		const auto anchor = TopDocumentPosition({});
		if (anchor > pdoc->LineStart(pcs->DocFromDisplay(topLine))) {
			_hiddenLeaseAnchor = anchor;
			_hiddenLeaseTop = topLine;
		}
	}

	bool ScintillaWinUI::SetVisibleLayoutRetention(bool enabled) noexcept
	{
		if (!enabled && (view.HasPendingLeadingLayouts() || view.repaintLeadingLayouts ||
			!view.completedLeadingLines.empty() || pendingWidthMeasure != WidthMeasure::none))
			_redrawPendingLeadingLayouts = true;
		if (!enabled) {
			RememberHiddenLeaseAnchor();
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
		_idleFinalized = true;
		RetireTextStoreQueues();
		try { _textStoreQueueTimer.Stop(); }
		catch (winrt::hresult_error const &error)
		{
			if (!::WinUIEditor::IsApartmentDisconnected(error.code())) throw;
		}
		StopTimers();
		ScintillaBase::Finalise();
		if (_tfDocumentManager)
		{
			_tfDocumentManager->Pop(TF_POPF_ALL);
			_tfThreadManager->Deactivate();
		}
		// Normal owning-thread finalization must also close a partially
		// initialized popup that never acquired a Scintilla list window.
		_mainWrapper->ReleaseAutocompletePopup();
		FinalizeAfterApartmentClosed();
		//DropRenderTarget(); // WinUI Todo
		/*::RevokeDragDrop(MainHWND());
		if (SUCCEEDED(hrOle)) {
			::OleUninitialize();
		}*/
		// WinUI Todo
	}

	void ScintillaWinUI::ForgetCallTipWindow(WinUIEditor::Wrapper const *wrapper) noexcept
	{
		// A popup child can release its last native reference after its wrapper
		// member is destroyed. Detach only this child's raw platform window.
		if (!wrapper) return;
		if (ct.wCallTip.GetID() == wrapper)
		{
			ct.wCallTip = nullptr;
			ct.wDraw = nullptr;
			ct.CallTipCancel();
		}
		// Cancellation clears Window::wid before closing the popup. Ownership
		// identity still lets that old child's retirement release its own slot.
		if (_callTipWrapper.get() == wrapper) _callTipWrapper.reset();
	}

	void ScintillaWinUI::FinalizeAfterApartmentClosed() noexcept
	{
		// No projected XAML calls are legal here. Retire raw list delegates and
		// window handles while their native wrappers still have strong owners.
		_mainWrapper->ReleaseAutocompletePopup(true);
		static_cast<Window &>(*ac.lb) = nullptr;
		ac.Cancel();
		ct.wCallTip = nullptr;
		ct.wDraw = nullptr;
		ct.CallTipCancel();
		if (const auto wrapper = std::exchange(_callTipWrapper, {})) wrapper->Retire(true);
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
		RetireTextStoreQueues();
		_idleSuspended = true;
		StopJournals();
		_coreTextComposition.reset();
		// Also used after normal owning-thread shutdown. Revocation removes
		// raw-this handlers before their source objects are released. Once
		// the apartment is gone, stopping timers or calling TSF on that
		// thread is impossible; only native/COM reference retirement remains.
		// Native/COM-only retirement remains nonthrowing after apartment loss,
		// even when the disconnected surface refuses callback unregistration.
		_mainWrapper->RetireSurface();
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
		++_textStoreSinkGeneration;
		_tfTextStoreACPSink = nullptr;
	}

	// TSF WinRT

	void ScintillaWinUI::OnTextRequested(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextTextRequestedEventArgs const &args)
	{
		TextStoreLockSession session(*this, READONLY);
		if (!session)
		{
			return;
		}

		LONG lastAcp = 0;
		if (TextStoreConversions::TryAcp(DocPositionToAcp(pdoc->Length()), lastAcp))
		{
			const auto request = args.Request();
			const auto range = request.Range();
			std::wstring text;
			if (ReadTextRange(range.StartCaretPosition, std::min<LONG>(range.EndCaretPosition, lastAcp), text))
				request.Text(text);
		}

		session.Finish();
	}

	void ScintillaWinUI::OnSelectionRequested(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextSelectionRequestedEventArgs const &args)
	{
		TextStoreLockSession session(*this, READONLY);
		if (!session)
		{
			return;
		}

		TS_SELECTION_ACP textSelection;
		ULONG sels;
		if (SUCCEEDED(GetSelection(TF_DEFAULT_SELECTION, 1, &textSelection, &sels)) && sels == 1)
		{
			args.Request().Selection(winrt::Windows::UI::Text::Core::CoreTextRange{ textSelection.acpStart, textSelection.acpEnd });
		}

		session.Finish();
	}

	void ScintillaWinUI::OnFocusRemoved(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::Foundation::IInspectable const &/*args*/)
	{
		if (_idleFinalized) return;
		SetFocusState(false);
	}

	bool ScintillaWinUI::HasRectangularPreeditRanges() const noexcept
	{
		return _textInputNotification && _textInputNotification->rectangularPreeditRanges;
	}

	bool ScintillaWinUI::InRectangularPreedit(LONG start, LONG end) const noexcept
	{
		return _tsfCore && _coreTextComposition && sel.IsRectangular() &&
			_coreTextComposition->inputEnd > _coreTextComposition->inputStart &&
			start >= _coreTextComposition->inputStart && end <= _coreTextComposition->inputEnd &&
			_coreTextComposition->documentRevision == DocumentRevision() &&
			_coreTextComposition->inputSelectionRevision == SelectionRevision();
	}

	// Project a verified part of the preedit relative to each row caret.
	// Rebuilding from display columns loses preedit ranges on thin rectangles.
	bool ScintillaWinUI::SelectRectangularInput(Sci::Position begin, Sci::Position finish)
	{
		const auto mainPosition = sel.MainCaret();
		const auto source = pdoc->AllView();
		if (begin < 0 || finish < begin || finish > pdoc->Length()) return false;
		for (size_t i = 0; i < sel.Count(); ++i) {
			const auto delta = sel.Range(i).caret.Position() - mainPosition;
			if (delta < -begin || delta > pdoc->Length() - finish) return false;
			for (auto j = begin; j < finish; ++j)
				if (source.CharAt(j + delta) != source.CharAt(j)) return false;
		}
		InvalidateWholeSelection();
		for (size_t i = 0; i < sel.Count(); ++i) {
			auto &row = sel.Range(i);
			const auto delta = row.caret.Position() - mainPosition;
			row = SelectionRange(finish + delta, begin + delta);
		}
		sel.selType = begin == finish ? Selection::SelTypes::thin : Selection::SelTypes::rectangle;
		sel.Rectangular() = SelectionRange(sel.RangeMain().caret, sel.Range(sel.Main() == 0 ? sel.Count() - 1 : 0).anchor);
		SelectionWritten(SelectionOrigin::Ordinary);
		ContainerNeedsUpdate(Update::Selection);
		InvalidateWholeSelection();
		return true;
	}

	void ScintillaWinUI::OnTextUpdating(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextTextUpdatingEventArgs const &args)
	{
		args.Result(winrt::Windows::UI::Text::Core::CoreTextTextUpdatingResult::Failed);
		TextStoreLockSession session(*this, READWRITE);
		if (!session)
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
			session.Finish();
			return;
		}
		// CoreText's selection and notification range describe the requested
		// text. Map both endpoints before applying secondary-caret corrections.
		LONG start{ selection.StartCaretPosition };
		LONG end{ selection.EndCaretPosition };
		std::wstring_view input{text.c_str(), text.size()};
		std::wstring canonical;
		const bool normalized = pdoc->eolMode == EndOfLine::Cr && input.find(L'\n') != std::wstring_view::npos;
		if (normalized) {
			canonical = TextStoreConversions::CanonicalInput(input, range.StartCaretPosition, &start, &end);
			input = canonical;
		}
		// Inside the primary insertion an endpoint is relative to the
		// resulting main caret. Outside it, recover the original ACP and
		// follow all edits, including secondary carets after the main one.
		const auto primaryEnd = range.StartCaretPosition + static_cast<LONG>(input.size());
		const auto original = [&](LONG point) -> LONG {
			if (point < range.StartCaretPosition) return point;
			if (point <= primaryEnd) return -1;
			return range.EndCaretPosition + replacement.overwritten + (point - primaryEnd);
		};
		std::array<LONG, 2> outside{original(start), original(end)};
		const bool track = sel.Count() > 1 && (outside[0] >= 0 || outside[1] >= 0);
		const bool rectangle = sel.IsRectangular() && !SelectionContainsProtected();
		TextStoreConversions::TextChangeResult result{};
		const auto hr = TextStoreBoundary([&]() -> HRESULT {
			return SetTextWithResult(range.StartCaretPosition, range.EndCaretPosition, input.data(),
				static_cast<ULONG>(input.size()), result, false, track ? &outside : nullptr);
		});
		const auto &chg = result.change;
		if (FAILED(hr)) {
			session.Finish();
			return;
		}

		LONG documentEnd = 0;
		const bool validDocument = TextStoreConversions::TryAcp(DocPositionToAcp(pdoc->Length()), documentEnd);
		const auto map = [&](LONG &point, LONG tracked) {
			if (track && tracked != -1) {
				if (tracked < 0) return false;
				// A right edge collapsed by overtype stays left of a secondary
				// insertion at that edge. If it followed the primary input it
				// must still include that input, in the final caret coordinates.
				point = inOverstrike && point > primaryEnd ? std::max(tracked, result.insertionEnd) : tracked;
				return true;
			}
			// With a single overtype caret the requested selection can
			// extend into or past the grapheme removed. Its far edge
			// follows the primary insertion even when the deletion collapsed
			// it to the insertion point (unlike a secondary caret).
			if (inOverstrike && tracked >= 0 && point > primaryEnd)
				return TextStoreConversions::TryAcpAdd(result.insertionEnd,
					std::max<LONG>(0, tracked - chg.acpOldEnd), point);
			return point < range.StartCaretPosition ||
				TextStoreConversions::TryAcpAdd(point, result.insertionEnd - primaryEnd, point);
		};
		bool validSelection = validDocument && map(start, outside[0]) && map(end, outside[1]);
		// CoreText has already applied its requested single range. Reconcile
		// any different actual interval, including a later secondary caret that
		// changes no coordinates of the main caret.
		const bool resynchronize = normalized || chg.acpStart != range.StartCaretPosition || chg.acpOldEnd != range.EndCaretPosition ||
			chg.acpNewEnd != replacement.end;
		validSelection = validSelection && TextStoreConversions::ValidRange(start, end, documentEnd);
		const auto rowStart = _coreTextComposition ? _coreTextComposition->inputStart : result.insertionStart;
		const auto rowEnd = _coreTextComposition ? _coreTextComposition->inputEnd : result.insertionEnd;
		const auto attachment = _documentAttachmentGeneration;
		bool roundedStart = false, roundedEnd = false, notifyLayout = false;
		if (validSelection && sel.selType == Selection::SelTypes::thin &&
			(start != result.insertionEnd || end != result.insertionEnd)) {
			validSelection = rectangle && sel.Empty() && rowEnd > rowStart && start >= rowStart && end <= rowEnd &&
				sel.MainCaret() == AcpToDocPosition(result.insertionEnd) &&
				SelectRectangularInput(AcpToDocPosition(start, &roundedStart), AcpToDocPosition(end, &roundedEnd));
		} else if (validSelection) {
			const auto anchor = AcpToDocPosition(start, &roundedStart);
			const auto caret = start == end ? anchor : AcpToDocPosition(end, &roundedEnd);
			SetTextStoreSelection(caret, anchor);
		}
		if (!validSelection || roundedStart || roundedEnd) {
			// The text was accepted. Report the actual selection when a requested
			// endpoint fell inside a surrogate pair or could not be applied.
			validSelection = false;
			TS_SELECTION_ACP current{};
			ULONG fetched = 0;
			if (SUCCEEDED(GetSelection(TS_DEFAULT_SELECTION, 1, &current, &fetched)) && fetched == 1) {
				start = current.acpStart;
				end = current.acpEnd;
				validSelection = true;
				// Queue the pending UI update while the text service owns the
				// lock, so idle paint cannot echo the correction back to it.
				if (roundedStart || roundedEnd) notifyLayout = NotifyUpdateUI();
				if (!resynchronize) sender.NotifySelectionChanged({ start, end });
			}
		}
		if (_coreTextComposition) {
			auto &composition = *_coreTextComposition;
			composition.documentRevision = DocumentRevision();
			composition.inputSelectionRevision = SelectionRevision();
		}
		if (resynchronize && validDocument && validSelection)
			sender.NotifyTextChanged({ 0, replacement.length }, documentEnd, { start, end });

		args.Result(winrt::Windows::UI::Text::Core::CoreTextTextUpdatingResult::Succeeded);

		// The update is fully applied before queued UI observers run. Recovery
		// may checkpoint visible preedit between keys, while undo still treats
		// the whole composition as one action. Preserve any caller's outer group.
		if (_journal && _coreTextComposition && pdoc->UndoSequenceDepth() == 1)
			_journal->CompleteEdit();
		session.Finish();
		// The queued UpdateUI still reached the app, but skipped the service.
		// Layout requests need the unlocked store and the original attachment.
		if (notifyLayout && !_idleFinalized && _tsfCore && attachment == _documentAttachmentGeneration && sender == _editContext)
			sender.NotifyLayoutChanged();
	}

	void ScintillaWinUI::OnSelectionUpdating(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextSelectionUpdatingEventArgs const &args)
	{
		args.Result(winrt::Windows::UI::Text::Core::CoreTextSelectionUpdatingResult::Failed);
		TextStoreLockSession session(*this, READWRITE);
		if (!session)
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

		session.Finish();
	}

	void ScintillaWinUI::OnFormatUpdating(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextFormatUpdatingEventArgs const &/*args*/)
	{
	}

	void ScintillaWinUI::OnLayoutRequested(winrt::Windows::UI::Text::Core::CoreTextEditContext const &/*sender*/, winrt::Windows::UI::Text::Core::CoreTextLayoutRequestedEventArgs const &args)
	{
		NOTEPADS_EDITOR_TRACE(tsfTrace, TsfLayoutRequested);
		TextStoreLockSession session(*this, READONLY);
		if (!session)
		{
			return;
		}

		// Both rectangles describe one layout. Discard the screen origin after this
		// request, since moving the window need not change the editor layout.
		const auto request = args.Request();
		const auto range = request.Range();
		WinUIEditor::Wrapper::WindowBounds windowBounds;
		RECT textRect{}, screenRect{};
		BOOL clipped;
		const auto textStatus = QueryTextExtent(0, range.StartCaretPosition, range.EndCaretPosition, &textRect, &clipped, windowBounds);
		const auto screenStatus = QueryScreenExtent(0, &screenRect, windowBounds);
		if (SUCCEEDED(textStatus))
		{
			// LayoutBoundsVisualPixels on Windows 1809+ should be useful but causes a crash
			request.LayoutBounds().TextBounds(winrt::Windows::Foundation::Rect{ static_cast<float>(textRect.left), static_cast<float>(textRect.top), static_cast<float>(textRect.right - textRect.left), static_cast<float>(textRect.bottom - textRect.top) });
		}

		if (SUCCEEDED(screenStatus))
		{
			request.LayoutBounds().ControlBounds(winrt::Windows::Foundation::Rect{ static_cast<float>(screenRect.left), static_cast<float>(screenRect.top), static_cast<float>(screenRect.right - screenRect.left), static_cast<float>(screenRect.bottom - screenRect.top) });
		}

		// Todo: Make a helper method for converting RECT to Windows.Foundation.Rect

		session.Finish();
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
		if (_idleFinalized) return;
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
		// Late completion still closes its undo group during retirement, but
		// cancellation must not start another document edit after that boundary.
		if (!_idleFinalized && composition->cancel && composition->undoStart >= 0 &&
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

	bool ScintillaWinUI::FinishCoreTextComposition()
	{
		if (!_tsfCore || !IsComposing()) return false;
		// CoreText has no terminate-composition API. Leave and re-enter its
		// focus scope before invalidating the document or its undo history.
		// Do not attempt that reentrantly while a text-service edit is in flight.
		if (HasTextStoreLock()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		const bool focused = hasFocus;
		SetFocusState(false);
		if (focused && !_idleFinalized) SetFocusState(true);
		return true;
	}

	void ScintillaWinUI::OnCaretTimerTick(winrt::Windows::Foundation::IInspectable const &/*sender*/, winrt::Windows::Foundation::IInspectable const &/*args*/)
	{
		if (!CanRunVisualTimers()) { if (!_idleFinalized) FineTickerCancel(TickReason::caret); return; }
		TickFor(TickReason::caret);
	}

	void ScintillaWinUI::OnScrollTimerTick(winrt::Windows::Foundation::IInspectable const &/*sender*/, winrt::Windows::Foundation::IInspectable const &/*args*/)
	{
		if (!CanRunVisualTimers()) { if (!_idleFinalized) FineTickerCancel(TickReason::scroll); return; }
		TickFor(TickReason::scroll);
	}

	void ScintillaWinUI::OnWidenTimerTick(winrt::Windows::Foundation::IInspectable const &/*sender*/, winrt::Windows::Foundation::IInspectable const &/*args*/)
	{
		if (_idleFinalized) return;
		if (!CanRunVisualTimers() || !view.RetainsVisibleLayouts()) {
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
		if (!CanRunVisualTimers()) { if (!_idleFinalized) FineTickerCancel(TickReason::dwell); return; }
		TickFor(TickReason::dwell);
	}

	// TSF COM

	// See http://web.archive.org/web/20091003084412/http://msdn.microsoft.com/en-us/magazine/cc187238.aspx
	// https://github.com/chromium/chromium/blob/main/ui/base/ime/win/tsf_text_store.cc

	IFACEMETHODIMP ScintillaWinUI::AdviseSink(REFIID riid, IUnknown *punk, DWORD dwMask)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (_idleFinalized) return RO_E_CLOSED;
			if (!punk || !IsEqualIID(riid, IID_ITextStoreACPSink)) return E_INVALIDARG;
			winrt::com_ptr<IUnknown> identity;
			const auto identified = punk->QueryInterface(IID_IUnknown, identity.put_void());
			if (FAILED(identified) || !identity) return E_UNEXPECTED;
			if (_sinkUnk)
			{
				if (identity != _sinkUnk) return CONNECT_E_ADVISELIMIT;
				_textStoreSinkMask = dwMask;
				return S_OK;
			}
			winrt::com_ptr<ITextStoreACPSink> sink;
			const auto queried = punk->QueryInterface(IID_ITextStoreACPSink, sink.put_void());
			if (FAILED(queried) || !sink) return CONNECT_E_ADVISELIMIT;
			_sinkUnk = std::move(identity);
			_tfTextStoreACPSink = std::move(sink);
			_textStoreSinkMask = dwMask;
			++_textStoreSinkGeneration;
			return S_OK;
		});
	}

	ScintillaWinUI::TextStoreLockSession::TextStoreLockSession(ScintillaWinUI &owner, DWORD lock, bool acquire, bool deferQueues) noexcept
		: _owner(acquire && owner.TsfCoreLock(lock) ? &owner : nullptr), _deferQueues(deferQueues)
	{
		// A reentrant text-service session does not inherit its calling app
		// notification's origin: the service already knows its own edits.
		if (_owner) _previousNotifyOrigin = std::exchange(owner._fromNotifyQueue, false);
	}

	ScintillaWinUI::TextStoreLockSession::~TextStoreLockSession() noexcept
	{
		try
		{
			Finish();
		}
		catch (...)
		{
			// Normal exits call Finish explicitly. A secondary drain failure
			// must not replace the body exception that caused this unwind.
		}
	}

	void ScintillaWinUI::TextStoreLockSession::Finish()
	{
		// A failed drain still releases this session. Never retry its queue
		// during destruction after propagating that failure to the caller.
		if (const auto owner = std::exchange(_owner, nullptr))
		{
			struct RestoreOrigin { bool &current, previous; ~RestoreOrigin() noexcept { current = previous; } } restore{owner->_fromNotifyQueue, _previousNotifyOrigin};
			owner->TsfCoreUnlock(_deferQueues);
		}
	}

	bool ScintillaWinUI::TsfCoreLock(DWORD lock) noexcept
	{
		if (!_idleFinalized && _lock == NONE)
		{
			_lock = static_cast<LockTypes>(lock);
			return true;
		}
		return false;
	}

	HRESULT ScintillaWinUI::TextStoreWriteAccess() const noexcept
	{
		// A granted callback can reentrantly retire its owner. Preserve that
		// session's lock until Finish, while refusing any further mutation.
		if (_idleFinalized) return RO_E_CLOSED;
		return _lock == READWRITE ? S_OK : TS_E_NOLOCK;
	}

	void ScintillaWinUI::TsfCoreUnlock(bool deferQueues)
	{
		// Complete the session before ordinary queued input. It must capture
		// and publish its own changes rather than look like TSF's locked edit.
		_lock = NONE;
		_lockAsync = NONE;
		_activeTextStoreSinkGeneration = 0;
		_multiInsert = 0;
		_multiCorrect = 0;
		if (deferQueues)
		{
			// Application changes and OnTextChange are forbidden inside the
			// classic RequestLock call, including after OnLockGranted returns.
			ScheduleTextStoreQueues();
		}
		else ProcessQueues();
	}

	void ScintillaWinUI::ScheduleTextStoreQueues(bool pendingLock)
	{
		if (_idleFinalized || _textStoreDrainScheduled) return;
		if (!pendingLock && msgq.empty() && notifyq.empty() && _deferredLock == NONE && !_drainingTextStoreQueues) return;
		if (!_textStoreQueueTickRevoker)
			_textStoreQueueTickRevoker = _textStoreQueueTimer.Tick(winrt::auto_revoke,
				[weak = get_weak()](auto const &, auto const &)
				{
					if (auto self = weak.get()) (void)self->DispatchTextStoreQueues();
				});
		_textStoreQueueTimer.Interval(winrt::Windows::Foundation::TimeSpan{std::chrono::milliseconds{1}});
		// Start before acknowledging any deferred lock. Once armed, failures
		// leave the timer running so accepted rights have an actual retry path.
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (_textStoreFault == 19) winrt::throw_hresult(E_ABORT);
		if (_textStoreFault == 20) throw std::bad_alloc();
#endif
		_textStoreQueueTimer.Start();
		_textStoreDrainScheduled = true;
	}

	void ScintillaWinUI::RetireTextStoreQueues() noexcept
	{
		_textStoreDrainScheduled = false;
		_deferredLock = NONE;
		_lockAsync = NONE;
		while (!msgq.empty()) msgq.pop();
		while (!notifyq.empty()) notifyq.pop();
		_textStoreQueueTickRevoker.revoke();
	}

	HRESULT ScintillaWinUI::DispatchTextStoreQueues() noexcept
	{
		if (!_textStoreDrainScheduled || _requestLockDepth || _lock != NONE || _drainingTextStoreQueues) return S_OK;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (_textStoreDeferredProbe && _textStoreDeferredProbe->hold) return S_OK;
#endif
		const auto result = TextStoreBoundary([&]() -> HRESULT
		{
			// Resolving the XAML owner pins it through notifications and prevents
			// a native TSF reference from dispatching into a retired wrapper.
			const auto owner = _wndProcTag.get();
			if (_idleFinalized || !owner)
			{
				_deferredLock = NONE;
				while (!msgq.empty()) msgq.pop();
				while (!notifyq.empty()) notifyq.pop();
				return RO_E_CLOSED;
			}
			struct DrainScope
			{
				bool &draining;
				~DrainScope() noexcept { draining = false; }
			} scope{_drainingTextStoreQueues};
			_drainingTextStoreQueues = true;
			// A read-only tentative group cannot be undone. Grant the lock so
			// TSF can inspect status and receive TS_E_READONLY from edits.
			if (_deferredLock == READWRITE && pdoc->TentativeActive() && !pdoc->IsReadOnly()) ImeEndComposition();
			ProcessQueues();
			// A reentrant application callback can start another tentative edit.
			// Keep the accepted write request armed for the next preparation tick.
			if (_deferredLock == READWRITE && pdoc->TentativeActive() && !pdoc->IsReadOnly()) return S_OK;
			if (_idleFinalized || !_tfTextStoreACPSink)
			{
				_deferredLock = NONE;
				return _idleFinalized ? RO_E_CLOSED : S_OK;
			}
			if (_deferredLock != NONE)
			{
				struct DeferredGrant
				{
					ScintillaWinUI &owner;
					LockTypes access;
					uint64_t sinkGeneration;
					bool delivered{};
					~DeferredGrant() noexcept
					{
						if (!delivered && !owner._idleFinalized && owner._textStoreSinkGeneration == sinkGeneration && owner._deferredLock != READWRITE)
							owner._deferredLock = access;
					}
				} grant{*this, std::exchange(_deferredLock, NONE), _textStoreSinkGeneration};
				HRESULT sessionResult = E_FAIL;
				return GrantTextStoreLock(grant.access, &sessionResult, &grant.delivered);
			}
			return S_OK;
		});
		if (FAILED(result)) errorStatus = Status::Failure;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (FAILED(result) && _textStoreDeferredProbe && (_textStoreDeferredProbe->retryHold || _textStoreDeferredProbe->reentrantPause))
		{
			++_textStoreDeferredProbe->failures;
			_textStoreDeferredProbe->hold = _textStoreDeferredProbe->retryHold;
			_textStoreFault = 0;
		}
#endif
		if (msgq.empty() && notifyq.empty() && _deferredLock == NONE)
		{
			_textStoreDrainScheduled = false;
			const auto stopped = TextStoreBoundary([&]() -> HRESULT { _textStoreQueueTimer.Stop(); return S_OK; });
			if (FAILED(stopped)) errorStatus = Status::Failure;
		}
		return result;
	}

	HRESULT ScintillaWinUI::GrantTextStoreLock(DWORD access, HRESULT *sessionResult, bool *delivered)
	{
		if (delivered) *delivered = false;
		const auto sink = _tfTextStoreACPSink;
		const auto sinkGeneration = _textStoreSinkGeneration;
		if (_idleFinalized || !sink) return CONNECT_E_NOCONNECTION;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (_textStoreFault == 7 || _textStoreFault == 8)
		{
			HRESULT nested = E_FAIL;
			winrt::check_hresult(RequestLock(_textStoreFault == 7 ? TS_LF_READ : TS_LF_READWRITE, &nested));
			if (nested != TS_S_ASYNC) winrt::throw_hresult(E_FAIL);
			winrt::throw_hresult(E_ABORT);
		}
#endif
		if (access == TS_LF_READWRITE)
		{
			view.imeCaretBlockOverride = false;
			if (!_idleSuspended && !_idleFinalized && _mainWrapper->IsDrawingVisible()) ShowCaretAtCurrentPosition();
		}
		TextStoreLockSession session(*this, access, true, true);
		if (!session) return E_UNEXPECTED;
		_activeTextStoreSinkGeneration = sinkGeneration;
		struct PendingUpgrade
		{
			ScintillaWinUI &owner;
			uint64_t sinkGeneration;
			void Transfer() noexcept
			{
				if (owner._lockAsync != NONE)
				{
					const auto pending = std::exchange(owner._lockAsync, NONE);
					if (!owner._idleFinalized && owner._textStoreSinkGeneration == sinkGeneration && owner._deferredLock != READWRITE) owner._deferredLock = pending;
				}
			}
			~PendingUpgrade() noexcept { Transfer(); }
		} upgrade{*this, sinkGeneration};
		if (_idleFinalized || sinkGeneration != _textStoreSinkGeneration || sink != _tfTextStoreACPSink) return CONNECT_E_NOCONNECTION;
		if (delivered) *delivered = true;
		const HRESULT granted = sink->OnLockGranted(_lock);
		// Nested acceptance is a promise independent of the outer callback's
		// result. Transfer during unwind too, before the lock session cleans up.
		upgrade.Transfer();
		session.Finish();
		*sessionResult = granted;
		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::UnadviseSink(IUnknown *punk)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (!punk) return E_INVALIDARG;
			winrt::com_ptr<IUnknown> identity;
			if (FAILED(punk->QueryInterface(IID_IUnknown, identity.put_void())) || !identity || identity != _sinkUnk)
				return CONNECT_E_NOCONNECTION;
			_sinkUnk = nullptr;
			_tfTextStoreACPSink = nullptr;
			_textStoreSinkMask = 0;
			_deferredLock = _lockAsync = NONE;
			++_textStoreSinkGeneration;
			return S_OK;
		});
	}

	IFACEMETHODIMP ScintillaWinUI::RequestLock(DWORD dwLockFlags, HRESULT *phrSession)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			struct RequestScope
			{
				unsigned int &depth;
				~RequestScope() noexcept { --depth; }
			} request{_requestLockDepth};
			++_requestLockDepth;
			if (phrSession == NULL)
			{
				return E_INVALIDARG;
			}
			*phrSession = E_FAIL;
			if (_idleFinalized) return RO_E_CLOSED;
			const auto access = dwLockFlags & TS_LF_READWRITE;
			if ((access != TS_LF_READ && access != TS_LF_READWRITE) ||
				(dwLockFlags & ~(TS_LF_SYNC | TS_LF_READWRITE))) return E_INVALIDARG;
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

			if (_lock != NONE && _activeTextStoreSinkGeneration != _textStoreSinkGeneration)
			{
				if (dwLockFlags & TS_LF_SYNC) *phrSession = TS_E_SYNCHRONOUS;
				else
				{
					ScheduleTextStoreQueues(true);
					if (_deferredLock != READWRITE) _deferredLock = static_cast<LockTypes>(access);
					*phrSession = TS_S_ASYNC;
				}
			}
			else if (_lock != NONE)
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
					ScheduleTextStoreQueues(true);
					_lockAsync = READWRITE;
					*phrSession = TS_S_ASYNC;
				}
				else
				{
					*phrSession = E_FAIL;
					hr = E_FAIL;
				}
			}
			else if (!msgq.empty() || !notifyq.empty() || _drainingTextStoreQueues || _requestLockDepth > 1 || _deferredLock != NONE ||
				(access == TS_LF_READWRITE && pdoc->TentativeActive() && !pdoc->IsReadOnly()))
			{
				// Report application changes before another grant. Rejected sync
				// requests never erase previously acknowledged asynchronous rights.
				// Only an accepted asynchronous request contributes new pending work.
				ScheduleTextStoreQueues(!(dwLockFlags & TS_LF_SYNC));
				if (dwLockFlags & TS_LF_SYNC) *phrSession = TS_E_SYNCHRONOUS;
				else
				{
					if (_deferredLock != READWRITE) _deferredLock = static_cast<LockTypes>(access);
					*phrSession = TS_S_ASYNC;
				}
			}
			else return GrantTextStoreLock(access, phrSession);

			return hr;
		});
	}

	void ScintillaWinUI::ProcessQueues()
	{
		if (_processingTextStoreQueues) return;
		struct DrainScope
		{
			ScintillaWinUI &owner;
			bool previousDrain, previousOrigin;
			~DrainScope() noexcept
			{
				owner._processingTextStoreQueues = false;
				owner._drainingTextStoreQueues = previousDrain;
				owner._fromNotifyQueue = previousOrigin;
			}
		} scope{*this, _drainingTextStoreQueues, _fromNotifyQueue};
		_processingTextStoreQueues = _drainingTextStoreQueues = true;
		do
		{
			_fromNotifyQueue = false;
			while (!msgq.empty())
			{
#ifdef EnableTsfDebugMessages
				DebugOut(L"Processing Queued Message\n");
#endif
				// A callback may partially execute before throwing. Retire the
				// current item first so a later drain cannot execute it twice.
				auto message = std::move(msgq.front());
				msgq.pop();
				ProcessMessage(message);
			}
			_fromNotifyQueue = true;
			while (!notifyq.empty())
			{
#ifdef EnableTsfDebugMessages
				DebugOut(L"Processing Queued Notification\n");
#endif
				auto message = std::move(notifyq.front());
				notifyq.pop();
				ProcessMessage(message);
			}
		} while (!msgq.empty() || !notifyq.empty());
	}

	IFACEMETHODIMP ScintillaWinUI::GetStatus(TS_STATUS *pdcs)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (!pdcs)
			{
				return E_INVALIDARG;
			}
			*pdcs = {};
			if (_idleFinalized) return RO_E_CLOSED;
			pdcs->dwStaticFlags = multipleSelection ? TF_SS_DISJOINTSEL : 0; // Todo: if multipleSelection changes, will this be a problem because it is a static flag? // Scintilla doesn't support regions, disjoint selections, etc.
			pdcs->dwDynamicFlags = pdoc->IsReadOnly() ? TS_SD_READONLY : 0; // Todo: TS_SS_TKBAUTOCORRECTENABLE, TS_SS_TKBPREDICTIONENABLE?
			return S_OK;
		});
	}

	IFACEMETHODIMP ScintillaWinUI::QueryInsert(LONG acpTestStart, LONG acpTestEnd, ULONG /*cch*/, LONG *pacpResultStart, LONG *pacpResultEnd)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (pacpResultStart) *pacpResultStart = 0;
			if (pacpResultEnd) *pacpResultEnd = 0;
			if (pacpResultStart == 0 || pacpResultEnd == 0)
			{
				return E_INVALIDARG;
			}
			if (_lock == NONE)
				return TS_E_NOLOCK;

			if (_idleFinalized) return RO_E_CLOSED;
			if (!TextStoreConversions::ValidRange(acpTestStart, acpTestEnd, DocPositionToAcp(pdoc->Length())))
			{
				return TS_E_INVALIDPOS;
			}

			// ACP offsets count UTF-16 units, while the document stores UTF-8 bytes.
			// A surrogate midpoint snaps forward to the next character boundary;
			// rounding both endpoints in the same direction keeps the range ordered.
			LONG start = 0, end = 0;
			if (!TextStoreConversions::TryAcpRange(DocPositionToAcp(AcpToDocPosition(acpTestStart)),
				DocPositionToAcp(AcpToDocPosition(acpTestEnd)), start, end)) return TS_E_INVALIDPOS;
			*pacpResultStart = start;
			*pacpResultEnd = end;

			return S_OK;
		});
	}

	IFACEMETHODIMP ScintillaWinUI::GetSelection(ULONG ulIndex, ULONG ulCount, TS_SELECTION_ACP *pSelection, ULONG *pcFetched)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (pcFetched) *pcFetched = 0;
			if (pSelection && ulCount) *pSelection = {};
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
			if (_idleFinalized) return RO_E_CLOSED;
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
		});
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
		CancelReplacementRestore();
		if (caretPosition == current.caret.Position())
			nextCaret.SetTrailingEdge(current.caret.TrailingEdge());
		if (anchorPosition == current.anchor.Position())
			nextAnchor.SetTrailingEdge(current.anchor.TrailingEdge());
		__super::SetSelection(nextCaret, nextAnchor);
	}

	IFACEMETHODIMP ScintillaWinUI::SetSelection(ULONG ulCount, const TS_SELECTION_ACP *pSelection)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			// UTF-16 idea
			if (pSelection == 0)
			{
				return E_INVALIDARG;
			}
			const auto access = TextStoreWriteAccess();
			if (FAILED(access)) return access;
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

			if (_multiCorrect != 0 && start == _multiInsert && end == start)
			{
				if (!TextStoreConversions::TryAcpAdd(start, _multiCorrect, start) ||
					!TextStoreConversions::TryAcpAdd(end, _multiCorrect, end)) return TS_E_INVALIDPOS;
			}
			if (!TextStoreConversions::ValidRange(start, end, DocPositionToAcp(pdoc->Length()))) return TS_E_INVALIDPOS;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (_textStoreFault == 1) winrt::throw_hresult(E_ABORT);
			if (_textStoreFault == 6) throw std::bad_alloc();
#endif
			// The correction belongs to one accepted selection echo. A second
			// SetSelection in the same lock names its own unadjusted ACPs.
			_multiInsert = 0;
			_multiCorrect = 0;

			switch (pSelection->style.ase)
			{
			case TsActiveSelEnd::TS_AE_START:
				SetTextStoreSelection(AcpToDocPosition(start), AcpToDocPosition(end));
				break;
			case TsActiveSelEnd::TS_AE_NONE:
				//DropCaret();
				//[[fallthrough]];
			case TsActiveSelEnd::TS_AE_END:
				// CoreText can send its selection separately from TextUpdating.
				// Keep the same logical row ranges for the next composition edit.
				if (InRectangularPreedit(start, end) && !SelectionContainsProtected()) {
					const auto begin = AcpToDocPosition(start);
					const auto finish = AcpToDocPosition(end);
					if (begin != sel.MainAnchor() || finish != sel.MainCaret()) {
						if (!SelectRectangularInput(begin, finish)) return TS_E_INVALIDPOS;
						_coreTextComposition->inputSelectionRevision = SelectionRevision();
					}
					break;
				}
				SetTextStoreSelection(AcpToDocPosition(end), AcpToDocPosition(start));
				break;
			}
	#ifdef EnableTsfDebugMessages
			DebugOut(L"SetSelection, ACP: %d, Sci: %d; ACP: %d, Sci: %d; Mode: %d\n", start, AcpToDocPosition(start), end, AcpToDocPosition(end), pSelection->style.ase);
	#endif
			return S_OK;
		});
	}

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	sptr_t ScintillaWinUI::ProbeTextStoreRead(sptr_t parameter)
	{
		// This private diagnostic opcode is excluded from Production builds.
		auto *probe = reinterpret_cast<TextStoreReadProbe *>(parameter);
		if (!probe || probe->magic != 0x4e505453 || probe->mode > 2 || probe->plainCapacity > 1024 ||
			probe->runCapacity > 33 || (probe->mode == 0 && probe->plainCapacity > 128))
			winrt::throw_hresult(E_INVALIDARG);
		const bool lock = !(probe->nullPointers & 32);
		TextStoreLockSession session(*this, READONLY, lock);
		if (lock && !session) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (probe->mode == 0)
		{
			const auto flags = probe->nullPointers;
			probe->status = GetText(probe->start, probe->end, flags & 1 ? nullptr : probe->text + 1,
				probe->plainCapacity, flags & 4 ? nullptr : &probe->plainCount,
				flags & 2 ? nullptr : probe->runs + 1, probe->runCapacity,
				flags & 8 ? nullptr : &probe->runCount, flags & 16 ? nullptr : &probe->next);
		}
		else if (probe->mode == 1)
		{
			std::wstring result;
			probe->status = ReadTextRange(probe->start, probe->end, result) && result.size() <= 1024 ? S_OK : E_FAIL;
			probe->plainCount = static_cast<ULONG>(result.size());
			probe->runCount = 0;
			probe->next = probe->end;
			if (SUCCEEDED(probe->status)) std::copy(result.begin(), result.end(), probe->text + 1);
		}
		else
		{
			probe->plainCount = static_cast<ULONG>(GetText(probe->plainCapacity,
				reinterpret_cast<sptr_t>(probe->text + 1)));
			probe->runCount = 0;
			probe->next = static_cast<LONG>(probe->plainCount);
			probe->status = S_OK;
		}
		session.Finish();
		return 1;
	}

	sptr_t ScintillaWinUI::ProbeTextStoreLock()
	{
		if (_lock != NONE || _fromNotifyQueue || !msgq.empty() || !notifyq.empty())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		// A failed assertion must not leave callbacks referring to this stack,
		// nor keep the isolated test control locked while reporting the failure.
		struct RestoreProbeState
		{
			ScintillaWinUI &owner;
			~RestoreProbeState() noexcept
			{
				while (!owner.msgq.empty()) owner.msgq.pop();
				while (!owner.notifyq.empty()) owner.notifyq.pop();
				owner._fromNotifyQueue = false;
				owner._lock = NONE;
			}
		} restore{*this};
		const auto require = [](bool condition, const char *message)
		{
			if (!condition) throw std::runtime_error(message);
		};
		const auto expectFailure = [&](auto &&action, HRESULT expected)
		{
			HRESULT actual = S_OK;
			try { action(); }
			catch (const winrt::hresult_error &error) { actual = error.code(); }
			require(actual == expected, "CoreText lock probe lost or suppressed the expected exception.");
		};
		const auto enqueue = [](auto &queue, std::function<void()> callback)
		{
			queue.push(std::make_unique<TextStoreQueueProbeMessage>(std::move(callback)));
		};
		const auto settled = [&]
		{
			return _lock == NONE && !_fromNotifyQueue && msgq.empty() && notifyq.empty();
		};
		sptr_t scenarios = 0;

		// A rejected session and the actual flags32 read-probe path own no lock.
		{
			TextStoreLockSession outer(*this, READONLY);
			require(static_cast<bool>(outer), "CoreText outer session did not acquire its lock.");
			{
				TextStoreLockSession rejected(*this, READWRITE);
				require(!rejected && _lock == READONLY, "A nested CoreText session acquired another owner's lock.");
				rejected.Finish();
				require(_lock == READONLY, "A rejected CoreText session released another owner's lock.");
			}
			TextStoreReadProbe read{};
			read.magic = 0x4e505453;
			read.nullPointers = 32;
			require(ProbeTextStoreRead(reinterpret_cast<sptr_t>(&read)) == 1 && read.status == S_OK && _lock == READONLY,
				"The flags32 read probe released or replaced its outer lock.");
			outer.Finish();
			outer.Finish();
			require(settled(), "CoreText repeated Finish did not leave an unlocked control.");
		}
		++scenarios;

		// A body exception drains both queues before releasing, without replacing
		// the exception that the CoreText getter, setter or edit could have raised.
		{
			int messages = 0, notifications = 0;
			expectFailure([&]
			{
				TextStoreLockSession session(*this, READWRITE);
				enqueue(msgq, [&] { require(_lock == NONE && !_fromNotifyQueue, "Wrong message-drain lock/origin."); ++messages; });
				enqueue(notifyq, [&] { require(_lock == NONE && _fromNotifyQueue, "Wrong notification-drain lock/origin."); ++notifications; });
				winrt::throw_hresult(E_ABORT);
			}, E_ABORT);
			require(messages == 1 && notifications == 1 && settled(), "CoreText body unwind did not drain and release exactly once.");
		}
		++scenarios;

		// Explicit Finish propagates a failed message once. Its destructor must
		// not retry the drain, and a later session recovers the remaining items.
		{
			int failed = 0, remaining = 0, notifications = 0;
			{
				TextStoreLockSession session(*this, READWRITE);
				enqueue(msgq, [&] { ++failed; winrt::throw_hresult(E_FAIL); });
				enqueue(msgq, [&] { ++remaining; });
				enqueue(notifyq, [&] { require(_fromNotifyQueue, "Recovered notification lost its origin."); ++notifications; });
				expectFailure([&] { session.Finish(); }, E_FAIL);
				session.Finish();
			}
			require(failed == 1 && remaining == 0 && notifications == 0 && _lock == NONE && !_fromNotifyQueue &&
				msgq.size() == 1 && notifyq.size() == 1, "A failed message was replayed or its remaining queue was discarded.");
			TextStoreLockSession recovery(*this, READONLY);
			recovery.Finish();
			require(failed == 1 && remaining == 1 && notifications == 1 && settled(), "The message queue did not recover after a failed Finish.");
		}
		++scenarios;

		// A partially executed notification is also retired once, while its
		// following item remains queued and the origin flag is restored on throw.
		{
			int failed = 0, remaining = 0;
			{
				TextStoreLockSession session(*this, READWRITE);
				enqueue(notifyq, [&] { require(_fromNotifyQueue, "Failed notification lost its origin."); ++failed; winrt::throw_hresult(E_FAIL); });
				enqueue(notifyq, [&] { require(_fromNotifyQueue, "Remaining notification lost its origin."); ++remaining; });
				expectFailure([&] { session.Finish(); }, E_FAIL);
			}
			require(failed == 1 && remaining == 0 && _lock == NONE && !_fromNotifyQueue && notifyq.size() == 1,
				"A failed notification was replayed or leaked its lock/origin.");
			TextStoreLockSession recovery(*this, READONLY);
			recovery.Finish();
			require(failed == 1 && remaining == 1 && settled(), "The notification queue did not recover after a failed Finish.");
		}
		++scenarios;

		// A secondary notification failure during body unwind must preserve the
		// original failure and leave later notifications recoverable, not replayed.
		{
			int failed = 0, remaining = 0;
			expectFailure([&]
			{
				TextStoreLockSession session(*this, READWRITE);
				enqueue(notifyq, [&] { ++failed; winrt::throw_hresult(E_FAIL); });
				enqueue(notifyq, [&] { ++remaining; });
				winrt::throw_hresult(E_ABORT);
			}, E_ABORT);
			require(failed == 1 && remaining == 0 && _lock == NONE && !_fromNotifyQueue && notifyq.size() == 1,
				"A secondary drain failure replaced the body failure or retained lock/origin state.");
			TextStoreLockSession recovery(*this, READONLY);
			recovery.Finish();
			require(failed == 1 && remaining == 1 && settled(), "CoreText unwind failed to retain only the remaining notification.");
		}
		++scenarios;

		// Validation/COM-failure returns call Finish before returning normally.
		// A queued failure must remain observable rather than be swallowed by RAII.
		{
			int failed = 0;
			expectFailure([&]
			{
				TextStoreLockSession session(*this, READWRITE);
				enqueue(msgq, [&] { ++failed; winrt::throw_hresult(E_FAIL); });
				session.Finish();
				return;
			}, E_FAIL);
			require(failed == 1 && settled(), "An ordinary CoreText return suppressed its drain failure.");
		}
		return scenarios + 1;
	}

	sptr_t ScintillaWinUI::ProbeTextStoreDeferred(sptr_t mode)
	{
		if (mode == 8)
		{
			// Exercise the central start path after terminal retirement too.
			FineTickerStart(TickReason::caret, 500, 0);
			FineTickerStart(TickReason::widen, 50, 0);
			return _idleFinalized && !_textStoreDrainScheduled && _deferredLock == NONE && _lockAsync == NONE &&
				msgq.empty() && notifyq.empty() && !_textStoreQueueTickRevoker && !_textStoreQueueTimer.IsEnabled() &&
				!_caretTimer.IsEnabled() && !_widenTimer.IsEnabled() &&
				(!_textStoreDeferredProbe || _textStoreDeferredProbe->writeGrants == 0) ? 1 : 0;
		}
		if (mode == 4)
		{
			if (!_textStoreDeferredProbe || !_textStoreDrainScheduled || !_textStoreQueueTimer.IsEnabled()) winrt::throw_hresult(E_FAIL);
			_textStoreDeferredProbe->hold = false;
			return 1;
		}
		if (mode == 6) return _textStoreDeferredProbe && _textStoreDeferredProbe->failures == 1 && _textStoreDeferredProbe->hold ? 1 : 0;
		const auto restore = [&]
		{
			if (const auto probe = std::exchange(_textStoreDeferredProbe, nullptr))
			{
				while (!msgq.empty()) msgq.pop();
				while (!notifyq.empty()) notifyq.pop();
				_textStoreDrainScheduled = false;
				_lock = _lockAsync = _deferredLock = NONE;
				_activeTextStoreSinkGeneration = 0;
				_tfTextStoreACPSink = probe->previousSink;
				_sinkUnk = probe->previousIdentity;
				_textStoreSinkMask = probe->previousMask;
				++_textStoreSinkGeneration;
				_tsfCore = probe->previousCore;
				hasFocus = probe->previousFocus;
				trackLineWidth = probe->previousTrackWidth;
				caret.period = probe->previousCaretPeriod;
				FineTickerCancel(TickReason::caret);
				FineTickerCancel(TickReason::widen);
				errorStatus = probe->previousStatus;
				_textStoreFault = 0;
				_textStoreQueueTimer.Stop();
			}
		};
		if (mode == 2) { restore(); return 0; }
		if (mode == 1)
		{
			const auto probe = _textStoreDeferredProbe;
			if (!probe) return 2;
			const auto fail = [&](const wchar_t *stage, HRESULT readStatus = E_PENDING, HRESULT readSession = E_PENDING)
			{
				const auto message = std::wstring(L"Deferred TSF diagnostic stage=") + stage +
					L", editVerified=" + std::to_wstring(probe->editVerified) +
					L", writeHR=" + std::to_wstring(probe->writeStatus) +
					L", change=[" + std::to_wstring(probe->writeChange.acpStart) + L"," + std::to_wstring(probe->writeChange.acpOldEnd) + L"," + std::to_wstring(probe->writeChange.acpNewEnd) + L"]" +
					L", visualPausePreserved=" + std::to_wstring(probe->visualPausePreserved) +
					L", visualAttempts=" + std::to_wstring(probe->visualAttempts) +
					L", indirectVisualAttempts=" + std::to_wstring(probe->indirectVisualAttempts) + L", centralWidenAttempted=" + std::to_wstring(probe->centralWidenAttempted) +
					L", canRunVisualTimers=" + std::to_wstring(CanRunVisualTimers()) +
					L", caretEnabled=" + std::to_wstring(_caretTimer.IsEnabled()) + L", widenEnabled=" + std::to_wstring(_widenTimer.IsEnabled()) +
					L", suspended=" + std::to_wstring(_idleSuspended) + L", finalized=" + std::to_wstring(_idleFinalized) +
					L", drawingVisible=" + std::to_wstring(_mainWrapper->IsDrawingVisible()) +
					L", accepted=" + std::to_wstring(probe->accepted) + L", reads=" + std::to_wstring(probe->readGrants) +
					L", expectedReads=" + std::to_wstring(probe->expectedReads) + L", writes=" + std::to_wstring(probe->writeGrants) +
					L", lock=" + std::to_wstring(_lock) + L", async=" + std::to_wstring(_lockAsync) + L", deferred=" + std::to_wstring(_deferredLock) +
					L", scheduled=" + std::to_wstring(_textStoreDrainScheduled) + L", msgq=" + std::to_wstring(msgq.size()) + L", notifyq=" + std::to_wstring(notifyq.size()) +
					L", requestDepth=" + std::to_wstring(_requestLockDepth) + L", freshReadHR=" + std::to_wstring(readStatus) + L", freshSessionHR=" + std::to_wstring(readSession);
				throw winrt::hresult_error(E_FAIL, winrt::hstring(message));
			};
			if (!probe->accepted || probe->readGrants != probe->expectedReads || probe->writeGrants != 1 ||
				_textStoreDrainScheduled || !msgq.empty() || !notifyq.empty() || _deferredLock != NONE) return 0;
			if (!probe->editVerified || !probe->visualPausePreserved || !(probe->indirectVisualAttempts & 1U) ||
				!probe->centralWidenAttempted || !(probe->visualAttempts & 2U) ||
				(!CanRunVisualTimers() && (_caretTimer.IsEnabled() || _widenTimer.IsEnabled()))) fail(L"post-write");
			probe->checkingSync = true;
			HRESULT session = E_FAIL;
			const auto status = RequestLock(TS_LF_READ | TS_LF_SYNC, &session);
			probe->checkingSync = false;
			if (FAILED(status) || FAILED(session) || _lock != NONE || _textStoreDrainScheduled) fail(L"fresh-read", status, session);
			restore();
			return 2;
		}
		if ((mode != 0 && mode != 3 && mode != 5 && mode != 7) || _textStoreDeferredProbe || _textStoreDrainScheduled || _lock != NONE ||
			!msgq.empty() || !notifyq.empty()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		auto probe = std::make_shared<TextStoreDeferredProbe>();
		probe->previousSink = _tfTextStoreACPSink;
		probe->previousIdentity = _sinkUnk;
		probe->previousMask = _textStoreSinkMask;
		probe->previousCore = _tsfCore;
		probe->previousFocus = hasFocus;
		probe->previousTrackWidth = trackLineWidth;
		probe->previousCaretPeriod = caret.period;
		probe->previousStatus = errorStatus;
		probe->hold = mode == 3;
		probe->retryHold = mode == 5;
		probe->reentrantPause = mode == 7;
		probe->expectedReads = mode == 3 || mode == 5 ? 0 : 1;
		_textStoreDeferredProbe = probe;
		auto sink = winrt::make_self<TextStoreProbeSink>();
		sink->granted = [probe, weak = get_weak()](DWORD access)
		{
			if (probe->checkingSync) return S_OK;
			if (access == TS_LF_READ)
			{
				++probe->readGrants;
				if (auto self = weak.get())
					self->notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([probe, weak]
					{
						if (auto owner = weak.get())
						{
							HRESULT result = E_FAIL;
							const auto status = owner->RequestLock(TS_LF_READWRITE, &result);
							probe->accepted = status == S_OK && result == TS_S_ASYNC && !owner->_requestLockDepth;
							if (probe->reentrantPause)
							{
								if (const auto control = owner->_wndProcTag.get().try_as<winrt::DUXC::Control>())
									control.Visibility(winrt::DUX::Visibility::Collapsed);
								owner->StopTimers();
								owner->_textStoreFault = 7;
							}
						}
					}));
			}
			else if (access == TS_LF_READWRITE)
			{
				++probe->writeGrants;
				if (auto owner = weak.get())
				{
					// Retained focus is possible until a queued focus change arrives.
					// Exercise the edit's real indirect caret start; the widen gate
					// has its own explicit request below, independent of painting.
					owner->hasFocus = true;
					owner->trackLineWidth = true;
					owner->caret.period = 500;
					owner->FineTickerCancel(TickReason::caret);
					owner->FineTickerCancel(TickReason::widen);
					probe->visualAttempts = 0;
					TS_TEXTCHANGE change{};
					probe->writeStatus = owner->SetText(0, 0, 0, L"x", 1, &change);
					probe->writeChange = change;
					probe->editVerified = probe->writeStatus == S_OK &&
						change.acpStart == 0 && change.acpOldEnd == 0 && change.acpNewEnd == 1;
					probe->indirectVisualAttempts = probe->visualAttempts;
					// Pure insertion need not invalidate widths, and hidden owners do
					// not paint. Exercise the central widen gate separately rather than
					// mistaking incidental painting for a guaranteed edit side effect.
					owner->FineTickerStart(TickReason::widen, 50, 0);
					probe->centralWidenAttempted = true;
					if (!owner->CanRunVisualTimers())
						probe->visualPausePreserved &= !owner->_caretTimer.IsEnabled() && !owner->_widenTimer.IsEnabled();
				}
			}
			return S_OK;
		};
		_tfTextStoreACPSink = sink.as<ITextStoreACPSink>();
		_sinkUnk = sink.as<IUnknown>();
		_textStoreSinkMask = TS_AS_ALL_SINKS;
		++_textStoreSinkGeneration;
		_tsfCore = false;
		HRESULT result = E_FAIL;
		if (mode == 3 || mode == 5)
		{
			notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([] {}));
			winrt::check_hresult(RequestLock(TS_LF_READWRITE, &result));
			probe->accepted = result == TS_S_ASYNC;
			if (mode == 5) _textStoreFault = 7;
		}
		else winrt::check_hresult(RequestLock(TS_LF_READ | TS_LF_SYNC, &result));
		if (probe->readGrants != probe->expectedReads || probe->writeGrants || !_textStoreDrainScheduled) winrt::throw_hresult(E_FAIL);
		return 1;
	}

	sptr_t ScintillaWinUI::ProbeTextStoreBoundaries()
	{
		using namespace TextStoreProbe;
		if (_lock != NONE || _fromNotifyQueue || !msgq.empty() || !notifyq.empty() || _textStoreDrainScheduled || _deferredLock != NONE)
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		struct Restore
		{
			ScintillaWinUI &owner;
			winrt::com_ptr<ITextStoreACPSink> sink;
			winrt::com_ptr<IUnknown> identity;
			DWORD mask;
			bool core, multiple, additional, notify, overtype;
			Status status;
			winrt::Windows::UI::Text::Core::CoreTextEditContext context;
			~Restore() noexcept
			{
				while (!owner.msgq.empty()) owner.msgq.pop();
				while (!owner.notifyq.empty()) owner.notifyq.pop();
				owner._tfTextStoreACPSink = std::move(sink);
				owner._sinkUnk = std::move(identity);
				owner._textStoreSinkMask = mask;
				++owner._textStoreSinkGeneration;
				owner._tsfCore = core;
				owner._editContext = context;
				owner.multipleSelection = multiple;
				owner.additionalSelectionTyping = additional;
				owner._shouldNotifyTsf = notify;
				owner.inOverstrike = overtype;
				owner._lock = owner._lockAsync = NONE;
				owner._activeTextStoreSinkGeneration = 0;
				owner._deferredLock = NONE;
				owner._textStoreDrainScheduled = false;
				try { owner._textStoreQueueTimer.Stop(); } catch (...) {}
				owner.errorStatus = status;
				owner._multiInsert = owner._multiCorrect = 0;
				owner._fromNotifyQueue = false;
				owner._textStoreFault = 0;
			}
		} restore{*this, std::move(_tfTextStoreACPSink), std::move(_sinkUnk), _textStoreSinkMask, _tsfCore, multipleSelection, additionalSelectionTyping, _shouldNotifyTsf, inOverstrike, errorStatus, _editContext};
		const auto require = [](bool condition, const char *message)
		{
			if (!condition) throw std::runtime_error(message);
		};
		const auto settled = [&]
		{
			return _lock == NONE && _lockAsync == NONE && _deferredLock == NONE && !_textStoreDrainScheduled &&
				!_multiInsert && !_multiCorrect && !_fromNotifyQueue;
		};
		const auto resetDocument = [&](bool multi)
		{
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("aa\rbb"));
			WndProc(Message::SetSelection, 3, 3);
			multipleSelection = additionalSelectionTyping = multi;
			if (multi)
			{
				WndProc(Message::AddSelection, 0, 0);
				WndProc(Message::SetMainSelection, 0, 0);
			}
		};
		auto sink = winrt::make_self<TextStoreProbeSink>();
		_tfTextStoreACPSink = sink.as<ITextStoreACPSink>();
		_sinkUnk = sink.as<IUnknown>();
		_textStoreSinkMask = TS_AS_ALL_SINKS;
		++_textStoreSinkGeneration;
		_tsfCore = false;
		sptr_t scenarios = 0;
		HRESULT sessionResult = S_OK;
		int grants = 0;
		{
			const auto composition = get_strong().as<ITfContextOwnerCompositionSink>();
			const auto before = _compositionCount;
			BOOL accepted = FALSE;
			require(composition->OnStartComposition(nullptr, nullptr) == E_INVALIDARG && _compositionCount == before,
				"A null composition acceptance output must not create composition state.");
			require(composition->OnStartComposition(nullptr, &accepted) == S_OK && accepted && _compositionCount == before + 1 &&
				composition->OnStartComposition(nullptr, nullptr) == E_INVALIDARG && _compositionCount == before + 1 &&
				composition->OnEndComposition(nullptr) == S_OK && _compositionCount == before,
				"Invalid nested composition admission changed the valid composition lifetime.");
			++scenarios;
		}
		{
			struct RestoreWidth
			{
				WinUIEditor::MainWrapper &wrapper;
				int width;
				~RestoreWidth() { wrapper.Width(width); }
			} restoreWidth{*_mainWrapper, _mainWrapper->Width()};
			_mainWrapper->Width(0);
			require(GetTextRectangle().Empty(), "The screen-ext fixture must have a genuinely empty/inverted text viewport.");
			sink->granted = [&](DWORD)
			{
				RECT rectangle{1, 2, 3, 4};
				_textStoreFault = 13;
				const auto status = GetScreenExt(0, &rectangle);
				_textStoreFault = 0;
				require(status == TS_E_NOLAYOUT && !rectangle.left && !rectangle.top && !rectangle.right && !rectangle.bottom,
					"An empty text viewport must not enter the projected rectangle transform.");
				return S_OK;
			};
			require(RequestLock(TS_LF_READ | TS_LF_SYNC, &sessionResult) == S_OK && sessionResult == S_OK && settled(),
				"The screen-ext fixture failed its real synchronous text-store session.");
			++scenarios;
		}
		sink->granted = [&](DWORD) { ++grants; return S_OK; };
		for (const auto flags : {DWORD{0}, DWORD{TS_LF_SYNC}, DWORD{4}, DWORD{TS_LF_READ | 8}})
			require(RequestLock(flags, &sessionResult) == E_INVALIDARG && grants == 0 && settled(),
				"Invalid classic TSF access flags granted or retained a lock.");
		++scenarios;

		// Connection attempts commit atomically, and identity controls both the
		// repeat-advise mask and retirement of accepted rights.
		TextStoreProbeIdentity unrelated;
		const auto sinkIdentity = sink.as<IUnknown>();
		require(AdviseSink(IID_ITextStoreACPSink, nullptr, TS_AS_ALL_SINKS) == E_INVALIDARG &&
			AdviseSink(IID_IUnknown, sinkIdentity.get(), TS_AS_ALL_SINKS) == E_INVALIDARG &&
			AdviseSink(IID_ITextStoreACPSink, &unrelated, TS_AS_ALL_SINKS) == CONNECT_E_ADVISELIMIT &&
			UnadviseSink(nullptr) == E_INVALIDARG && UnadviseSink(&unrelated) == CONNECT_E_NOCONNECTION &&
			AdviseSink(IID_ITextStoreACPSink, sinkIdentity.get(), TS_AS_TEXT_CHANGE) == S_OK && _textStoreSinkMask == TS_AS_TEXT_CHANGE,
			"Text-store sink identity, null validation or repeat-advise mask is inconsistent.");
		require(UnadviseSink(sinkIdentity.get()) == S_OK && !_sinkUnk && !_tfTextStoreACPSink &&
			AdviseSink(IID_ITextStoreACPSink, &unrelated, TS_AS_ALL_SINKS) == CONNECT_E_ADVISELIMIT && !_sinkUnk && !_tfTextStoreACPSink &&
			unrelated.references == 1 && UnadviseSink(sinkIdentity.get()) == CONNECT_E_NOCONNECTION &&
			AdviseSink(IID_ITextStoreACPSink, sinkIdentity.get(), TS_AS_ALL_SINKS) == S_OK,
			"A failed sink QI left a partial connection or unadvise prevented a new connection.");
		++scenarios;

		// RequestLock returns before queued application callbacks run. Invoke
		// the actual timer dispatcher afterward to inspect failures/recovery.
		int failed = 0, remaining = 0;
		sink->granted = [&](DWORD)
		{
			notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([&] { ++failed; winrt::throw_hresult(E_ABORT); }));
			notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([&] { ++remaining; }));
			return S_OK;
		};
		require(RequestLock(TS_LF_READWRITE | TS_LF_SYNC, &sessionResult) == S_OK &&
			failed == 0 && remaining == 0 && _lock == NONE && _textStoreDrainScheduled,
			"Classic TSF dispatched application notifications inside RequestLock.");
		require(DispatchTextStoreQueues() == E_ABORT && failed == 1 && remaining == 0 && _lock == NONE &&
			_textStoreDrainScheduled && notifyq.size() == 1,
			"A failed deferred notification lost its remaining queue or its scheduled retry.");
		sink->granted = [](DWORD) { return S_OK; };
		require(DispatchTextStoreQueues() == S_OK && remaining == 1 &&
			notifyq.empty() && settled(), "Classic TSF did not recover the remaining queue exactly once.");
		++scenarios;

		// A nested accepted upgrade survives either a throwing or failing outer
		// grant. A later notification failure retains its armed retry as well.
		for (const bool throws : {false, true})
		{
			int upgraded = 0;
			sink->granted = [&](DWORD flags) -> HRESULT
			{
				if (flags == TS_LF_READWRITE) { ++upgraded; return S_OK; }
				HRESULT accepted = E_FAIL;
				require(RequestLock(TS_LF_READWRITE, &accepted) == S_OK && accepted == TS_S_ASYNC,
					"The failing outer grant did not acknowledge its nested asynchronous upgrade.");
				_multiInsert = _multiCorrect = 7;
				notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([] { winrt::throw_hresult(E_FAIL); }));
				if (throws) winrt::throw_hresult(E_ABORT);
				return E_ABORT;
			};
			require(RequestLock(TS_LF_READ | TS_LF_SYNC, &sessionResult) == (throws ? E_ABORT : S_OK) &&
				(throws || sessionResult == E_ABORT) && _lock == NONE && _lockAsync == NONE &&
				!_multiInsert && !_multiCorrect && _deferredLock == READWRITE && _textStoreDrainScheduled,
				"Classic TSF outer failure dropped accepted rights, leaked state or replaced its primary failure.");
			require(DispatchTextStoreQueues() == E_FAIL && upgraded == 0 && _deferredLock == READWRITE &&
				_textStoreDrainScheduled, "A failed deferred notification dropped accepted asynchronous rights.");
			require(DispatchTextStoreQueues() == S_OK && upgraded == 1 && settled(),
				"The armed retry did not serve the accepted upgrade after the outer and notification failures.");
			++scenarios;
		}
		grants = 0;
		sink->granted = [&](DWORD flags)
		{
			++grants;
			if (flags == TS_LF_READ)
			{
				HRESULT upgraded = E_FAIL;
				require(RequestLock(TS_LF_READWRITE, &upgraded) == S_OK && upgraded == TS_S_ASYNC,
					"Classic TSF lost the supported asynchronous read-to-write upgrade.");
			}
			else require(flags == TS_LF_READWRITE, "Classic TSF granted an invalid access mode.");
			return S_OK;
		};
		require(RequestLock(TS_LF_READ | TS_LF_SYNC, &sessionResult) == S_OK && grants == 1 && _textStoreDrainScheduled,
			"Classic TSF did not defer its acknowledged read-to-write upgrade.");
		require(DispatchTextStoreQueues() == S_OK && grants == 2 && settled(),
			"Classic TSF did not finish a successful deferred upgraded session.");
		++scenarios;

		resetDocument(false);
		grants = 0;
		int changes = 0;
		sink->changed = [&](const TS_TEXTCHANGE &)
		{
			require(!_requestLockDepth && _lock == NONE, "TSF OnTextChange ran inside RequestLock or a document lock.");
			++changes;
		};
		sink->granted = [&](DWORD access)
		{
			++grants;
			if (access == TS_LF_READ)
				notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([&]
				{
					require(!_requestLockDepth && _lock == NONE, "The post-grant callback still owns a classic TSF lock.");
					HRESULT deferred = E_FAIL;
					require(RequestLock(TS_LF_READWRITE, &deferred) == S_OK && deferred == TS_S_ASYNC,
						"A write request during deferred application changes was not acknowledged.");
					require(RequestLock(TS_LF_READ, &deferred) == S_OK && deferred == TS_S_ASYNC && _deferredLock == READWRITE,
						"A later read downgraded an accepted asynchronous write request.");
					require(RequestLock(TS_LF_READ | TS_LF_SYNC, &deferred) == S_OK && deferred == TS_E_SYNCHRONOUS &&
						_deferredLock == READWRITE, "A rejected synchronous request discarded accepted asynchronous rights.");
				}));
			else
			{
				require(access == TS_LF_READWRITE, "Deferred TSF rights did not retain write access.");
				msgq.push(std::make_unique<TextStoreQueueProbeMessage>([&]
				{
					require(!_requestLockDepth && _lock == NONE, "An application edit ran in the granting lock session.");
					WndProc(Message::AddText, 1, reinterpret_cast<sptr_t>("x"));
				}));
			}
			return S_OK;
		};
		require(RequestLock(TS_LF_READ | TS_LF_SYNC, &sessionResult) == S_OK && grants == 1 && changes == 0,
			"The initial read request dispatched a post-grant application change.");
		require(DispatchTextStoreQueues() == S_OK && grants == 2 && changes == 0 && _textStoreDrainScheduled,
			"An acknowledged post-grant write was lost, or its new edit ran in the same drain.");
		require(DispatchTextStoreQueues() == S_OK && changes == 1 && settled(),
			"The later application edit was not reported outside RequestLock exactly once.");
		sink->changed = {};
		sink->granted = [](DWORD) { return S_OK; };
		++scenarios;

		resetDocument(false);
		pdoc->TentativeStart();
		WndProc(Message::AddText, 1, reinterpret_cast<sptr_t>("t"));
		grants = changes = 0;
		sink->granted = [&](DWORD access) { require(access == TS_LF_READWRITE, "Tentative preparation granted the wrong rights."); ++grants; return S_OK; };
		sink->changed = [&](const TS_TEXTCHANGE &)
		{
			require(!_requestLockDepth && _lock == NONE, "Tentative undo reported a text change inside RequestLock.");
			++changes;
		};
		require(msgq.empty() && notifyq.empty() && settled() && !_textStoreQueueTimer.IsEnabled(),
			"The rejected-sync fixture must begin with no asynchronous work.");
		for (const auto fault : std::array<uint8_t, 3>{0, 19, 20})
		{
			_textStoreFault = fault;
			require(RequestLock(TS_LF_READWRITE | TS_LF_SYNC, &sessionResult) == S_OK &&
				sessionResult == TS_E_SYNCHRONOUS && grants == 0 && pdoc->TentativeActive() && settled() && !_textStoreQueueTimer.IsEnabled(),
				"A rejected synchronous request scheduled nonexistent work or entered the failing timer Start path.");
		}
		_textStoreFault = 0;
		int rejectedQueued = 0;
		notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([&] { ++rejectedQueued; }));
		require(RequestLock(TS_LF_READWRITE | TS_LF_SYNC, &sessionResult) == S_OK &&
			sessionResult == TS_E_SYNCHRONOUS && _textStoreDrainScheduled && _textStoreQueueTimer.IsEnabled() &&
			DispatchTextStoreQueues() == S_OK && rejectedQueued == 1 && settled() && pdoc->TentativeActive(),
			"Rejected synchronous admission must still schedule and drain existing application work.");
		require(RequestLock(TS_LF_READWRITE, &sessionResult) == S_OK && sessionResult == TS_S_ASYNC,
			"Tentative application changes did not retain an asynchronous write request.");
		require(DispatchTextStoreQueues() == S_OK && grants == 1 && changes > 0 && !pdoc->TentativeActive() &&
			AutomationText(0, pdoc->Length()) == L"aa\rbb" && settled(),
			"Tentative application preparation did not finish before the deferred write grant.");
		sink->changed = {};
		sink->granted = [](DWORD) { return S_OK; };
		++scenarios;

		{
			const auto history = undoSelectionHistoryOption;
			ChangeUndoSelectionHistory(UndoSelectionHistoryOption::Enabled);
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("a"));
			WndProc(Message::BeginUndoAction, 0, 0);
			for (int i = 0; i < 16; ++i)
				WndProc(Message::AddText, 4, reinterpret_cast<sptr_t>("\xf0\x9f\x98\x80"));
			WndProc(Message::EndUndoAction, 0, 0);
			int updates = 0, selections = 0;
			bool ordered = true;
			sink->selected = [&] { ordered &= updates == ++selections; };
			TS_TEXTCHANGE change{};
			sink->changed = [&](const TS_TEXTCHANGE &value) { ++updates; change = value; };
			WndProc(Message::Undo, 0, 0);
			require(updates == 1 && change.acpStart == 0 && change.acpOldEnd == 33 && change.acpNewEnd == 1,
				"Grouped undo must send a single text change in UTF-16 units.");
			WndProc(Message::Redo, 0, 0);
			require(updates == 2 && change.acpStart == 0 && change.acpOldEnd == 1 && change.acpNewEnd == 33,
				"Grouped redo must send a single text change in UTF-16 units.");
			sink->changed = {};
			sink->selected = {};
			require(ordered && selections == 2, "TSF must receive each grouped text change before its restored selection.");
			for (const auto option : {UndoSelectionHistoryOption::Enabled, UndoSelectionHistoryOption::Disabled}) {
				ChangeUndoSelectionHistory(option);
				WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("prefix_abcd"));
				WndProc(Message::SetSel, 7, 11);
				WndProc(Message::Clear, 0, 0);
				updates = selections = 0;
				sink->changed = [&](const TS_TEXTCHANGE &value) { ++updates; change = value; };
				sink->selected = [&] { ordered &= updates == ++selections; };
				WndProc(Message::Undo, 0, 0);
				sink->changed = {};
				sink->selected = {};
				require(ordered && updates == 1 && selections == 1 && sel.MainCaret() == 11 &&
					change.acpStart == 7 && change.acpOldEnd == 7 && change.acpNewEnd == 11,
					"Short history replay must notify the exact text span before its restored range.");
			}
			ChangeUndoSelectionHistory(history);
		}
		++scenarios;

		struct Utf8Change { std::string_view raw; LONG units; };
		for (const auto fixture : std::array{
			Utf8Change{std::string_view("\xc3(", 2), 2}, Utf8Change{std::string_view("\xe1\x80", 2), 2},
			Utf8Change{"\xef\xbf\xbf" "a", 2}, Utf8Change{"\xef\xbf\xbf\na", 3},
			Utf8Change{"\xef\xb7\x90" "a", 2}, Utf8Change{"\xf0\x9f\xbf\xbf" "a", 3}})
		{
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(""));
			TS_TEXTCHANGE change{};
			sink->changed = [&](const TS_TEXTCHANGE &value) { change = value; };
			WndProc(Message::AddText, fixture.raw.size(), reinterpret_cast<sptr_t>(fixture.raw.data()));
			LONG last = -1;
			{
				TextStoreLockSession read(*this, READONLY);
				require(GetEndACP(&last) == S_OK, "The UTF-8 fixture could not read its actual ACP end under the granted lock.");
				read.Finish();
			}
			require(change.acpStart == 0 && change.acpOldEnd == 0 && change.acpNewEnd == fixture.units && last == fixture.units,
				"UTF-8 text-change notifications, noncharacter scalars and the maintained ACP end disagree.");
			WndProc(Message::ClearAll, 0, 0);
			require(change.acpStart == 0 && change.acpOldEnd == fixture.units && change.acpNewEnd == 0,
				"UTF-8 insertion/deletion notifications disagree on ACP units.");
			sink->changed = {};
		}
		{
			// The mixed tail forces indexed reverse lookup. A midpoint is
			// rounded forward, but CR and LF still occupy separate ACPs.
			const std::string prefix = "a\r" + std::string(8192, 'x');
			const auto raw = prefix + "\xf0\x9f\x98\x80\xe4\xb8\xad\x80\r\nz";
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(raw.c_str()));
			const auto base = static_cast<Sci::Position>(prefix.size());
			constexpr std::array<int, 8> expected{0, 4, 4, 7, 8, 9, 10, 11};
			for (size_t i = 0; i < expected.size(); ++i) {
				bool midpoint = i != 1;
				const auto acp = base + static_cast<Sci::Position>(i);
				const auto pos = AcpToDocPosition(acp, &midpoint);
				require(pos == base + expected[i] && midpoint == (i == 1) && DocPositionToAcp(pos) == acp + midpoint,
					"Indexed tail lookup must agree on scalar boundaries and surrogate midpoints.");
			}
			WndProc(Message::ClearAll, 0, 0);
		}
		++scenarios;
		struct LegacyChange { int codePage; CharacterSet characterSet; std::string_view raw; LONG units; };
		for (const auto &fixture : std::array{
			LegacyChange{932, CharacterSet::Default, std::string_view("\x81 ", 2), 2},
			LegacyChange{932, CharacterSet::Default, std::string_view("\x81\n" "a", 3), 3},
			LegacyChange{0, CharacterSet::ShiftJis, std::string_view("\x82\xa0", 2), 2},
			LegacyChange{932, CharacterSet::Ansi, std::string_view("\x82\xa0", 2), 1}})
		{
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(""));
			WndProc(Message::SetCodePage, fixture.codePage, 0);
			WndProc(Message::StyleSetCharacterSet, StyleDefault, static_cast<sptr_t>(fixture.characterSet));
			TS_TEXTCHANGE change{};
			sink->changed = [&](const TS_TEXTCHANGE &value) { change = value; };
			WndProc(Message::AddText, fixture.raw.size(), reinterpret_cast<sptr_t>(fixture.raw.data()));
			LONG last = -1;
			{
				TextStoreLockSession read(*this, READONLY);
				require(GetEndACP(&last) == S_OK, "The malformed DBCS fixture could not read the actual ACP end under its lock.");
				read.Finish();
			}
			require(last == fixture.units &&
				change.acpStart == 0 && change.acpOldEnd == 0 && change.acpNewEnd == last,
				"A malformed DBCS lead swallowed a following space or line ending in its text-change notification.");
			WndProc(Message::ClearAll, 0, 0);
			require(change.acpStart == 0 && change.acpOldEnd == last && change.acpNewEnd == 0,
				"Malformed DBCS insertion/deletion notifications disagree with the document ACP count.");
			sink->changed = {};
		}
		WndProc(Message::SetCodePage, CpUtf8, 0);
		WndProc(Message::StyleSetCharacterSet, StyleDefault, static_cast<sptr_t>(CharacterSet::Default));
		++scenarios;

		WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(""));
		WndProc(Message::SetCodePage, 932, 0);
		WndProc(Message::AddText, 1, reinterpret_cast<sptr_t>("\x81"));
		int queuedChanges = 0;
		sink->changed = [&](const TS_TEXTCHANGE &change)
		{
			const TS_TEXTCHANGE expected = queuedChanges++ == 0 ? TS_TEXTCHANGE{0, 1, 1} : TS_TEXTCHANGE{0, 0, 1};
			require(change.acpStart == expected.acpStart && change.acpOldEnd == expected.acpOldEnd && change.acpNewEnd == expected.acpNewEnd,
				"A queued text-change notification recomputed boundaries after a later neighboring edit.");
		};
		{
			TextStoreLockSession session(*this, READWRITE, true, true);
			_fromNotifyQueue = true;
			pdoc->InsertString(1, "@");
			pdoc->InsertString(0, "q");
			_fromNotifyQueue = false;
			session.Finish();
		}
		require(queuedChanges == 0 && _textStoreDrainScheduled && DispatchTextStoreQueues() == S_OK &&
			queuedChanges == 2 && settled() && AutomationText(0, pdoc->Length()) == L"q\u3000",
			"Queued DBCS boundary changes were lost or no longer describe their original document versions.");
		sink->changed = {};
		WndProc(Message::SetCodePage, CpUtf8, 0);
		++scenarios;

		WndProc(Message::SetEOLMode, static_cast<uptr_t>(EndOfLine::Cr), 0);
		struct MutationCase
		{
			const char *source;
			Sci::Position start, end;
			std::wstring_view text, expected;
			TS_TEXTCHANGE change;
			LONG insertionStart, insertionEnd;
			int codePage{CpUtf8};
			bool overtype{}, multi{};
		};
		for (const bool atSelection : {false, true})
			for (const auto &fixture : std::array{
				MutationCase{"ab", 1, 1, L"x\r\ny\n", L"ax\ry\rb", {1, 1, 5}, 1, 5},
				MutationCase{"a", 1, 1, L"x\r\ny\n", L"ax\ry\r", {1, 1, 5}, 1, 5},
				MutationCase{"", 0, 0, L"\u4f60\u597d", L"\u4f60\u597d", {0, 0, 2}, 0, 2},
				MutationCase{"", 0, 0, L"\u00e9a", L"\u00e9a", {0, 0, 2}, 0, 2},
				MutationCase{"", 0, 0, L"\U0001f600a", L"\U0001f600a", {0, 0, 3}, 0, 3},
				MutationCase{"\x81", 1, 1, L"@", L"\u3000", {0, 1, 1}, 0, 1, 932},
				MutationCase{"A\xf0\x9f\x98\x80" "B", 1, 5, L"\u00e9", L"A\u00e9B", {1, 3, 2}, 1, 2},
				MutationCase{"ab", 0, 0, L"\U0001f600", L"\U0001f600b", {0, 1, 2}, 0, 2, CpUtf8, true},
				MutationCase{"aa\rbb", 3, 3, L"\u00e9", L"\u00e9aa\r\u00e9bb", {0, 3, 5}, 0, 1, CpUtf8, false, true}})
			{
				inOverstrike = false;
				WndProc(Message::ClearAll, 0, 0);
				WndProc(Message::SetCodePage, fixture.codePage, 0);
				WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(fixture.source));
				WndProc(Message::SetSel, fixture.start, fixture.end);
				multipleSelection = additionalSelectionTyping = fixture.multi;
				if (fixture.multi) { WndProc(Message::AddSelection, 0, 0); WndProc(Message::SetMainSelection, 1, 0); }
				inOverstrike = fixture.overtype;
				TextStoreLockSession session(*this, READWRITE);
				TS_TEXTCHANGE actual{};
				LONG start = -1, end = -1;
				const auto status = atSelection ? InsertTextAtSelection(0, fixture.text.data(), static_cast<ULONG>(fixture.text.size()), &start, &end, &actual) :
					SetText(0, static_cast<LONG>(DocPositionToAcp(SelectionStart().Position())), static_cast<LONG>(DocPositionToAcp(SelectionEnd().Position())),
						fixture.text.data(), static_cast<ULONG>(fixture.text.size()), &actual);
				TS_SELECTION_ACP selection{};
				ULONG fetched = 0;
				require(status == S_OK && actual.acpStart == fixture.change.acpStart && actual.acpOldEnd == fixture.change.acpOldEnd &&
					actual.acpNewEnd == fixture.change.acpNewEnd && AutomationText(0, pdoc->Length()) == fixture.expected &&
					GetSelection(TS_DEFAULT_SELECTION, 1, &selection, &fetched) == S_OK && fetched == 1 &&
					selection.acpStart == fixture.insertionEnd && selection.acpEnd == fixture.insertionEnd &&
					(!atSelection || (start == fixture.insertionStart && end == fixture.insertionEnd)),
					"A TSF mutator confused its aggregate text-change interval with the actual main insertion range.");
				if (fixture.text == L"x\r\ny\n")
				{
					LONG last = -1;
					require(GetEndACP(&last) == S_OK && last == static_cast<LONG>(fixture.expected.size()),
						"Classic TSF returned the unnormalized document length.");
					// With a trailing 'b', the raw endpoint is a valid request to
					// move past that character. At EOF only SetText can echo it.
					TS_SELECTION_ACP echo{6, 6, {TS_AE_END, FALSE}};
					if (last == 5 && atSelection) {
						require(SetSelection(1, &echo) == TS_E_INVALIDPOS,
							"InsertTextAtSelection incorrectly accepted a raw out-of-bounds ACP.");
						echo.acpStart = echo.acpEnd = end;
					}
					require(SetSelection(1, &echo) == S_OK && DocPositionToAcp(sel.MainCaret()) == last,
						"CRLF normalization misdirected an explicit ACP or lost an unambiguous SetText echo.");
				}
				session.Finish();
				require(settled() && !_textInputNotification && _shouldNotifyTsf,
					"A raw TSF mutator retained its suppressed notification collector or session state.");
				++scenarios;
			}
		for (const bool atSelection : {false, true})
		{
			inOverstrike = false;
			resetDocument(true);
			TextStoreLockSession session(*this, READWRITE);
			TS_TEXTCHANGE change{};
			LONG start = -1, end = -1;
			const auto status = atSelection ? InsertTextAtSelection(0, L"x\r\ny", 4, &start, &end, &change) :
				SetText(0, 3, 3, L"x\r\ny", 4, &change);
			const LONG endpoint = atSelection ? end : 7;
			TS_SELECTION_ACP echo{endpoint, endpoint, {TS_AE_END, FALSE}};
			require(status == S_OK && (!atSelection || (start == 6 && end == 9)) &&
				AutomationText(0, pdoc->Length()) == L"x\ryaa\rx\rybb" &&
				SetSelection(1, &echo) == S_OK && DocPositionToAcp(sel.MainCaret()) == 9,
				"Classic TSF lost or double-applied a secondary insertion shift after CRLF normalization.");
			session.Finish();
			require(settled(), "A normalized multi-caret write retained transient text-store state.");
			++scenarios;
		}
		{
			resetDocument(true);
			TextStoreLockSession session(*this, READWRITE);
			TS_TEXTCHANGE change{};
			TS_SELECTION_ACP range{7, 10, {TS_AE_END, FALSE}};
			require(SetText(0, 3, 3, L"x\r\ny", 4, &change) == S_OK &&
				SetSelection(1, &range) == S_OK && DocPositionToAcp(sel.MainAnchor()) == 7 &&
				DocPositionToAcp(sel.MainCaret()) == 10,
				"Classic TSF interpreted an explicit selection range as a caret echo.");
			session.Finish();
			++scenarios;
		}
		// CP0 retains single-byte geometry even when its font charset encodes
		// a BMP character as two bytes. The main insertion is the last two ACPs.
		for (const bool atSelection : {false, true})
		{
			inOverstrike = false;
			multipleSelection = additionalSelectionTyping = false;
			WndProc(Message::SetCodePage, 0, 0);
			WndProc(Message::StyleSetCharacterSet, StyleDefault, static_cast<sptr_t>(CharacterSet::ShiftJis));
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("ab"));
			WndProc(Message::SetSel, 2, 2);
			multipleSelection = additionalSelectionTyping = true;
			WndProc(Message::AddSelection, 0, 0);
			WndProc(Message::SetMainSelection, 0, 0);
			require(CodePageOfDocument() == 932 && pdoc->dbcsCodePage == 0,
				"The legacy insertion fixture did not establish distinct encoding and document geometry.");
			TextStoreLockSession session(*this, READWRITE);
			TS_TEXTCHANGE change{};
			LONG start = -1, end = -1;
			const auto status = atSelection ? InsertTextAtSelection(0, L"\u3042", 1, &start, &end, &change) : SetText(0, 2, 2, L"\u3042", 1, &change);
			std::string raw(static_cast<size_t>(pdoc->Length()), '\0');
			pdoc->GetCharRange(raw.data(), 0, pdoc->Length());
			TS_SELECTION_ACP selection{};
			ULONG fetched = 0;
			require(status == S_OK && raw == std::string_view("\x82\xa0" "ab\x82\xa0", 6) &&
				change.acpStart == 0 && change.acpOldEnd == 2 && change.acpNewEnd == 6 &&
				GetSelection(TS_DEFAULT_SELECTION, 1, &selection, &fetched) == S_OK && fetched == 1 &&
				selection.acpStart == 6 && selection.acpEnd == 6 && (!atSelection || (start == 4 && end == 6)),
				"A legacy multi-caret mutator confused UTF16 input length with its actual encoded main insertion range.");
			session.Finish();
			require(settled(), "The legacy multi-caret insertion retained transient text-store state.");
			++scenarios;
		}
		inOverstrike = false;
		WndProc(Message::StyleSetCharacterSet, StyleDefault, static_cast<sptr_t>(CharacterSet::Default));
		WndProc(Message::SetCodePage, CpUtf8, 0);

		// Accepted rights are consumed when the callback is entered, rather
		// than when visual preparation begins. Cover both coalescing orders.
		for (const auto fault : std::array<uint8_t, 2>{7, 8})
		{
			resetDocument(false);
			grants = 0;
			sink->granted = [&](DWORD access)
			{
				require(access == TS_LF_READWRITE, "A retried pre-grant failure lost accepted write access.");
				++grants;
				return S_OK;
			};
			notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([] {}));
			require(RequestLock(fault == 7 ? TS_LF_READWRITE : TS_LF_READ, &sessionResult) == S_OK &&
				sessionResult == TS_S_ASYNC && grants == 0, "The pre-grant fixture did not acknowledge deferred rights.");
			_textStoreFault = fault;
			require(DispatchTextStoreQueues() == E_ABORT && grants == 0 && _deferredLock == READWRITE &&
				_textStoreDrainScheduled && !_drainingTextStoreQueues && _lock == NONE,
				"A preparation exception discarded or downgraded accepted rights before callback delivery.");
			_textStoreFault = 0;
			require(DispatchTextStoreQueues() == S_OK && grants == 1 && settled(),
				"The armed retry did not deliver accepted rights after pre-grant failure.");
			++scenarios;
		}
		grants = 0;
		sink->granted = [&](DWORD) -> HRESULT { ++grants; winrt::throw_hresult(E_ABORT); };
		notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([] {}));
		require(RequestLock(TS_LF_READWRITE, &sessionResult) == S_OK && sessionResult == TS_S_ASYNC,
			"The entered-callback fixture did not acknowledge deferred rights.");
		require(DispatchTextStoreQueues() == E_ABORT && grants == 1 && settled() &&
			DispatchTextStoreQueues() == S_OK && grants == 1,
			"A throwing callback that was already entered was incorrectly granted a second time.");
		sink->granted = [](DWORD) { return S_OK; };
		++scenarios;

		// A document-swap notification may disconnect its sink reentrantly.
		// Never send the following selection change through that retired sink.
		resetDocument(false);
		int selections = 0;
		changes = 0;
		sink->selected = [&] { ++selections; };
		sink->changed = [&](const TS_TEXTCHANGE &)
		{
			++changes;
			require(UnadviseSink(sinkIdentity.get()) == S_OK, "A text-change callback could not retire its connection.");
		};
		OnSetDocPointer(0, 0);
		require(changes == 1 && selections == 0 && !_tfTextStoreACPSink,
			"A document swap used a disconnected sink for its follow-up selection notification.");
		sink->changed = {}; sink->selected = {};
		require(AdviseSink(IID_ITextStoreACPSink, sinkIdentity.get(), TS_AS_ALL_SINKS) == S_OK,
			"A retired document-swap sink could not reconnect.");
		WndProc(Message::SetCodePage, CpUtf8, 0);
		++scenarios;

		// Re-advising inside a granted session cannot grant the new connection
		// reentrantly or transfer the retired connection's accepted upgrade.
		auto nextSink = winrt::make_self<TextStoreProbeSink>();
		const auto nextIdentity = nextSink.as<IUnknown>();
		grants = 0;
		nextSink->granted = [&](DWORD access) { require(access == TS_LF_READWRITE, "Reconnected sink lost write rights."); ++grants; return S_OK; };
		sink->granted = [&](DWORD) -> HRESULT
		{
			require(UnadviseSink(sinkIdentity.get()) == S_OK &&
				AdviseSink(IID_ITextStoreACPSink, nextIdentity.get(), TS_AS_ALL_SINKS) == S_OK,
				"A granted sink could not atomically retire and replace its connection.");
			HRESULT nested = E_FAIL;
			require(RequestLock(TS_LF_READWRITE, &nested) == S_OK && nested == TS_S_ASYNC && grants == 0,
				"A new sink was granted inside the retired connection's active session.");
			return S_OK;
		};
		require(RequestLock(TS_LF_READ | TS_LF_SYNC, &sessionResult) == S_OK && grants == 0 &&
			DispatchTextStoreQueues() == S_OK && grants == 1 && settled(),
			"The deferred dispatcher did not serve the new connection's accepted rights exactly once.");
		require(UnadviseSink(nextIdentity.get()) == S_OK &&
			AdviseSink(IID_ITextStoreACPSink, sinkIdentity.get(), TS_AS_ALL_SINKS) == S_OK,
			"The reconnection fixture could not restore the original connection.");
		sink->granted = [](DWORD) { return S_OK; };
		++scenarios;

		resetDocument(false);
		int staleChanges = 0, sinkSwaps = 0;
		nextSink->changed = [&](const TS_TEXTCHANGE &) { ++staleChanges; };
		{
			using WndProcFunction = decltype(_wndProc);
			struct RestoreWndProc
			{
				WndProcFunction &current;
				WndProcFunction previous;
				~RestoreWndProc() noexcept { current = std::move(previous); }
			} callback{_wndProc, _wndProc};
			_wndProc = [&, previous = callback.previous](auto const &owner, UINT message, WPARAM wParam, LPARAM lParam) -> LRESULT
			{
				const auto result = previous ? previous(owner, message, wParam, lParam) : 0;
				if (message == WM_NOTIFY && !sinkSwaps)
				{
					const auto notification = reinterpret_cast<const NotificationData *>(lParam);
					if (notification->nmhdr.code == Notification::Modified && FlagSet(notification->modificationType, ModificationFlags::InsertText))
					{
						++sinkSwaps;
						require(UnadviseSink(sinkIdentity.get()) == S_OK &&
							AdviseSink(IID_ITextStoreACPSink, nextIdentity.get(), TS_AS_ALL_SINKS) == S_OK,
							"An insertion observer could not replace its classic TSF connection.");
					}
				}
				return result;
			};
			ProcessCharacterReceivedMessage(u'\u00e9');
			require(sinkSwaps == 1 && staleChanges == 0 && AutomationText(0, pdoc->Length()) == L"aa\r\u00e9bb",
				"Direct character input reported an edit preceding the replacement sink's connection.");
			ProcessCharacterReceivedMessage(u'\u00e9');
			require(staleChanges == 1, "The replacement sink did not receive its later real character edit exactly once.");
		}
		nextSink->changed = {};
		require(UnadviseSink(nextIdentity.get()) == S_OK &&
			AdviseSink(IID_ITextStoreACPSink, sinkIdentity.get(), TS_AS_ALL_SINKS) == S_OK,
			"The character-input fixture could not restore its original sink.");
		++scenarios;

		// These faults enter the actual raw mutator vtables, rather than merely
		// testing the exception helper in isolation. The partial edit is retained.
		sink->granted = [](DWORD) { return S_OK; };
		for (const auto fault : std::array<uint8_t, 5>{1, 2, 3, 4, 6})
		{
			resetDocument(false);
			TextStoreLockSession session(*this, READWRITE);
			_textStoreFault = fault;
			TS_SELECTION_ACP selection{0, 0, {TS_AE_END, FALSE}};
			TS_TEXTCHANGE change{};
			LONG start = 0, end = 0;
			const auto hr = fault == 1 || fault == 6 ? SetSelection(1, &selection) :
				fault == 2 ? SetText(0, 3, 3, L"x", 1, &change) :
				fault == 3 ? InsertTextAtSelection(0, L"x", 1, &start, &end, &change) : OnEndComposition(nullptr);
			require(hr == (fault == 6 ? E_OUTOFMEMORY : E_ABORT), "A raw TSF mutation leaked or masked its C++ exception.");
			_textStoreFault = 0;
			session.Finish();
			require(settled(), "A failed raw TSF mutation retained transient session state.");
			++scenarios;
		}

		for (const bool previous : {false, true})
		{
			resetDocument(false);
			_shouldNotifyTsf = previous;
			_textStoreFault = 9;
			HRESULT thrown = S_OK;
			try { ProcessCharacterReceivedMessage(u'\u00e9'); } catch (...) { thrown = winrt::to_hresult(); }
			_textStoreFault = 0;
			require(thrown == E_ABORT && _shouldNotifyTsf == previous && AutomationText(0, pdoc->Length()) == L"aa\rbb",
				"A failed direct character insertion changed the previous TSF notification policy.");
			_shouldNotifyTsf = true;
			changes = 0;
			sink->changed = [&](const TS_TEXTCHANGE &) { ++changes; };
			ProcessCharacterReceivedMessage(u'\u00e9');
			require(changes == 1 && _shouldNotifyTsf && AutomationText(0, pdoc->Length()) == L"aa\r\u00e9bb",
				"A later real character insertion remained muted or reported duplicate TSF text changes.");
			sink->changed = {};
			++scenarios;
		}

		const auto callTip = winrt::make_self<CallTipCallback>(_mainWrapper, get_strong()).as<IVirtualSurfaceUpdatesCallbackNative>();
		for (const auto fault : std::array<uint8_t, 2>{10, 11})
		{
			_textStoreFault = fault;
			require(callTip->UpdatesNeeded() == (fault == 10 ? E_ABORT : E_OUTOFMEMORY),
				"The raw CallTip surface callback allowed a native exception across its COM ABI.");
			_textStoreFault = 0;
			++scenarios;
		}

		struct InputCase
		{
			const char *source;
			Sci::Position start, end;
			std::u16string_view input;
			std::wstring_view expected;
			TS_TEXTCHANGE change;
			LONG caret;
			bool overtype{}, multi{};
			int blocked{}; // Read-only, actual native read lease, protected style, or masked public notifications.
			int codePage{CpUtf8};
		};
		for (const bool core : {false, true})
		{
			size_t inputCase = 0;
			for (const auto &fixture : std::array{
				InputCase{"", 0, 0, u"\xdc00", L"\ufffd", {0, 0, 1}, 1},
				InputCase{"ab", 0, 0, u"\u00e9", L"ab", {}, 0, false, false, 1},
				InputCase{"ab", 0, 0, u"\u00e9", L"ab", {}, 0, false, false, 2},
				InputCase{"ab", 0, 1, u"\u00e9", L"ab", {}, 0, false, false, 3},
				InputCase{"ab", 0, 0, u"\u00e9", L"\u00e9ab", {0, 0, 1}, 1},
				InputCase{"ab", 0, 0, u"\u00e9", L"\u00e9b", {0, 1, 1}, 1, true},
				InputCase{"\xf0\x9f\x98\x80" "b", 0, 0, u"\u00e9", L"\u00e9b", {0, 2, 1}, 1, true},
				InputCase{"A\xf0\x9f\x98\x80" "B", 1, 5, u"\u00e9", L"A\u00e9B", {1, 3, 2}, 2},
				InputCase{"a\r\nb", 1, 3, u"\u00e9", L"a\u00e9b", {1, 3, 2}, 2},
				InputCase{"aa\rbb", 3, 3, u"\u00e9", L"\u00e9aa\r\u00e9bb", {0, 3, 5}, 5, false, true},
				InputCase{"aa\rbb", 3, 3, u"\u00e9", L"\u00e9a\r\u00e9b", {0, 4, 4}, 4, true, true},
				InputCase{"ab", 0, 0, u"\U0001f600", L"\U0001f600ab", {0, 0, 2}, 2},
				InputCase{"ab", 0, 0, u"\U0001f600", L"\U0001f600b", {0, 1, 2}, 2, true},
				InputCase{"ab", 0, 0, u"\u00e9", L"\u00e9ab", {0, 0, 1}, 1, false, false, 4},
				InputCase{"\x81", 1, 1, u"@", L"\u3000", {0, 1, 1}, 1, false, false, 0, 932}})
			{
				const auto caseIndex = inputCase++;
				struct RestoreInput
				{
					ScintillaWinUI &owner;
					winrt::Windows::UI::Text::Core::CoreTextEditContext context;
					ModificationFlags mask;
					bool overtype, changeable, readOnly, core, keyConsumed, lease{}, protectionChanged{};
					void RestoreProtection()
					{
						if (!protectionChanged) return;
						owner.WndProc(Message::StyleSetChangeable, 0, changeable);
						owner.RefreshStyleData();
						const bool expected = std::any_of(owner.vs.styles.begin(), owner.vs.styles.end(),
							[](const auto &style) { return style.IsProtected(); });
						if (owner.vs.ProtectionActive() != expected) throw std::runtime_error("The protected-input fixture did not restore its actual style cache.");
						protectionChanged = false;
					}
					~RestoreInput() noexcept
					{
						if (lease) owner.ReleaseReadLease();
						owner.pdoc->SetReadOnly(readOnly);
						try { RestoreProtection(); } catch (...) { owner.errorStatus = Status::Failure; }
						owner.inOverstrike = overtype;
						owner.modEventMask = mask;
						owner._editContext = context;
						owner._tsfCore = core;
						owner.lastKeyDownConsumed = keyConsumed;
					}
				} inputState{*this, _editContext, modEventMask, inOverstrike, vs.styles[0].changeable, pdoc->IsReadOnly(), _tsfCore, lastKeyDownConsumed};
				_tsfCore = false;
				_tfTextStoreACPSink = sink.as<ITextStoreACPSink>();
				WndProc(Message::ClearAll, 0, 0);
				WndProc(Message::SetCodePage, fixture.codePage, 0);
				WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(fixture.source));
				WndProc(Message::SetSel, fixture.start, fixture.end);
				multipleSelection = additionalSelectionTyping = fixture.multi;
				if (fixture.multi) { WndProc(Message::AddSelection, 0, 0); WndProc(Message::SetMainSelection, 0, 0); }
				inOverstrike = fixture.overtype;
				lastKeyDownConsumed = false;
				auto context = winrt::make_self<EditContext>();
				int notices = 0;
				const auto sourceBytes = pdoc->Length();
				const auto sourceUnits = DocPositionToAcp(sourceBytes);
				struct ClearInputObservers
				{
					TextStoreProbeSink &sink;
					EditContext &context;
					~ClearInputObservers() noexcept
					{
						sink.changed = nullptr;
						context.changed = nullptr;
						context.selected = nullptr;
					}
				} observers{*sink.get(), *context.get()};
				const auto observe = [&](const TS_TEXTCHANGE &actual)
				{
					++notices;
					if (actual.acpStart != fixture.change.acpStart || actual.acpOldEnd != fixture.change.acpOldEnd ||
						actual.acpNewEnd != fixture.change.acpNewEnd)
					{
						const auto range = [](const TS_TEXTCHANGE &value) {
							return std::to_string(value.acpStart) + "," + std::to_string(value.acpOldEnd) + "," + std::to_string(value.acpNewEnd);
						};
						throw std::runtime_error("Direct input range mismatch: case=" + std::to_string(caseIndex) +
							" core=" + std::to_string(core) + " cp=" + std::to_string(fixture.codePage) +
							" blocked=" + std::to_string(fixture.blocked) + " overtype=" + std::to_string(fixture.overtype) +
							" multi=" + std::to_string(fixture.multi) + " notice=" + std::to_string(notices) +
							" inputUnits=" + std::to_string(fixture.input.size()) + " sourceBytes=" + std::to_string(sourceBytes) +
							" sourceUnits=" + std::to_string(sourceUnits) + " documentBytes=" + std::to_string(pdoc->Length()) +
							" documentUnits=" + std::to_string(DocPositionToAcp(pdoc->Length())) +
							" expected=[" + range(fixture.change) + "] actual=[" + range(actual) + "]");
					}
				};
				context->changed = [&](CoreTextRange range, int32_t length, CoreTextRange selection)
				{
					observe({range.StartCaretPosition, range.EndCaretPosition, range.StartCaretPosition + length});
					require(selection.StartCaretPosition == fixture.caret && selection.EndCaretPosition == fixture.caret,
						"CoreText direct-input reporting did not retain the actual final main selection.");
				};
				sink->changed = observe;
				_tsfCore = core;
				if (core) _editContext = context.as<CoreTextEditContext>();
				if (fixture.blocked == 1) pdoc->SetReadOnly(true);
				if (fixture.blocked == 2) { AcquireReadLease(); inputState.lease = true; }
				if (fixture.blocked == 3)
				{
					inputState.protectionChanged = true;
					WndProc(Message::StyleSetChangeable, 0, 0);
					RefreshStyleData();
					require(vs.ProtectionActive() && RangeContainsProtected(SelectionStart().Position(), SelectionEnd().Position()),
						"The protected-input fixture did not activate real selection protection.");
				}
				if (fixture.blocked == 4) modEventMask = ModificationFlags::None;
				for (const auto character : fixture.input) ProcessCharacterReceivedMessage(character);
				require(notices == (fixture.blocked > 0 && fixture.blocked < 4 ? 0 : 1) && _shouldNotifyTsf &&
					!_textInputNotification && AutomationText(0, pdoc->Length()) == fixture.expected,
					"Rejected, overtype, selection, CRLF or multi-caret input reported the wrong actual text change.");
				inputState.RestoreProtection();
				sink->changed = {};
				++scenarios;
			}
			WndProc(Message::SetCodePage, CpUtf8, 0);
			resetDocument(false);
			int notices = 0;
			const auto observe = [&](const TS_TEXTCHANGE &change)
			{
				++notices;
				require(change.acpStart == 3 && change.acpOldEnd == 3 && change.acpNewEnd == 4,
					"An interrupted direct-input body lost its completed mutation range.");
			};
			struct RestoreInputContext
			{
				winrt::Windows::UI::Text::Core::CoreTextEditContext &current, previous;
				bool &flag;
				bool value;
				~RestoreInputContext() noexcept { current = previous; flag = value; }
			} restoreContext{_editContext, _editContext, _tsfCore, _tsfCore};
			auto context = winrt::make_self<EditContext>();
			context->changed = [&](CoreTextRange range, int32_t length, CoreTextRange selection)
			{
				observe({range.StartCaretPosition, range.EndCaretPosition, range.StartCaretPosition + length});
				require(selection.StartCaretPosition == 4 && selection.EndCaretPosition == 4,
					"CoreText direct-input unwind reported a stale selection.");
				if (core) winrt::throw_hresult(E_FAIL);
			};
			sink->changed = observe;
			_tsfCore = core;
			if (core) _editContext = context.as<CoreTextEditContext>();
			errorStatus = Status::Ok;
			_textStoreFault = 12;
			HRESULT thrown = S_OK;
			try { ProcessCharacterReceivedMessage(u'\u00e9'); } catch (...) { thrown = winrt::to_hresult(); }
			_textStoreFault = 0;
			require(thrown == E_ABORT && notices == 1 && _shouldNotifyTsf && !_textInputNotification &&
				AutomationText(0, pdoc->Length()) == L"aa\r\u00e9bb" && (!core || errorStatus == Status::Failure),
				"Direct-input unwind muted a completed edit or failed to restore notification ownership.");
			sink->changed = {};
			++scenarios;
		}

		_tsfCore = true;
		_tfTextStoreACPSink = nullptr;
		auto selectionArgs = winrt::make_self<SelectionUpdate>();
		{
			TextStoreLockSession outer(*this, READONLY);
			OnSelectionUpdating(nullptr, selectionArgs.as<CoreTextSelectionUpdatingEventArgs>());
			require(selectionArgs->result == CoreTextSelectionUpdatingResult::Failed && _lock == READONLY,
				"A CoreText selection update reported success after failing to acquire its lock.");
			outer.Finish();
		}
		++scenarios;

		for (const int fault : {0, 1, 2})
		{
			_tsfCore = false;
			resetDocument(true);
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			int notices = 0;
			context->changed = [&](CoreTextRange range, int32_t length, CoreTextRange selection)
			{
				++notices;
				require(range.StartCaretPosition == 0 && range.EndCaretPosition == 6 && length == 7 &&
					selection.StartCaretPosition == 5 && selection.EndCaretPosition == 5,
					"CoreText multi-caret resynchronization described the wrong old/new document.");
				if (fault == 1) winrt::throw_hresult(E_ABORT);
			};
			auto args = winrt::make_self<TextUpdate>();
			args->range = {3, 3}; args->selection = {4, 4}; args->text = L"x";
			_textStoreFault = fault == 2 ? 5 : 0;
			HRESULT thrown = S_OK;
			try { OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>()); }
			catch (...) { thrown = winrt::to_hresult(); }
			_textStoreFault = 0;
			require(thrown == (fault == 1 ? E_ABORT : S_OK) && settled() &&
				args->result == (fault ? CoreTextTextUpdatingResult::Failed : CoreTextTextUpdatingResult::Succeeded) &&
				notices == (fault == 2 ? 0 : 1) && AutomationText(0, pdoc->Length()) == L"xaa\rxbb",
				"CoreText text updates leaked correction state, suppressed a failure, or changed multi-caret semantics.");
			++scenarios;
		}
		for (const bool overtype : {false, true})
		{
			_tsfCore = false;
			resetDocument(true);
			WndProc(Message::SetMainSelection, 1, 0);
			inOverstrike = overtype;
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			int notices = 0;
			context->changed = [&](CoreTextRange range, int32_t length, CoreTextRange selection)
			{
				++notices;
				require(range.StartCaretPosition == 0 && range.EndCaretPosition == 6 && length == (overtype ? 5 : 7) &&
					selection.StartCaretPosition == 1 && selection.EndCaretPosition == 1,
					"CoreText missed a secondary edit that did not move the main insertion endpoint.");
			};
			auto args = winrt::make_self<TextUpdate>();
			args->range = {0, 0}; args->selection = {1, 1}; args->text = L"x";
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			require(notices == 1 && args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
				AutomationText(0, pdoc->Length()) == (overtype ? L"xa\rxb" : L"xaa\rxbb"),
				"A successful CoreText update failed to resynchronize an additional caret after the main caret.");
			inOverstrike = false;
			++scenarios;
		}
		// A completed CoreText session must release its lock before actual
		// queued keys, including messages appended by notification callbacks.
		{
			const auto previousContext = _editContext;
			struct RestoreContext { decltype(_editContext) &current, previous; ~RestoreContext() { current = previous; } } restoreContext{_editContext, previousContext};
			_tsfCore = false;
			_tfTextStoreACPSink = nullptr;
			multipleSelection = additionalSelectionTyping = false;
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("ab"));
			WndProc(Message::SetSel, 2, 2);
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			int changes = 0, selections = 0, reentrant = 0;
			CoreTextRange textSelection{-1, -1}, lastSelection{-1, -1};
			struct ClearQueueObservers
			{
				EditContext &context;
				~ClearQueueObservers() noexcept { context.changed = nullptr; context.selected = nullptr; }
			} observers{*context.get()};
			context->changed = [&](CoreTextRange range, int32_t length, CoreTextRange selection) {
				require(_lock == NONE && range.StartCaretPosition == 1 && range.EndCaretPosition == 2 && length == 0,
					"Queued Backspace lost its actual CoreText deletion notification.");
				textSelection = selection;
				++changes;
			};
			context->selected = [&](CoreTextRange selection) {
				require(_lock == NONE, "Queued key selection was reported inside its completed lock.");
				lastSelection = selection;
				++selections;
			};
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			TextStoreLockSession session(*this, READWRITE);
			msgq.push(std::make_unique<KeyMessage>(KeyMessage::KeyEventType::KeyDown, winrt::Windows::System::VirtualKey::Back,
				winrt::Windows::System::VirtualKeyModifiers::None, false));
			notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([&] {
				msgq.push(std::make_unique<KeyMessage>(KeyMessage::KeyEventType::KeyDown, winrt::Windows::System::VirtualKey::Left,
					winrt::Windows::System::VirtualKeyModifiers::None, false));
				msgq.push(std::make_unique<TextStoreQueueProbeMessage>([&] { ++reentrant; }));
			}));
			session.Finish();
			const bool settledNow = settled();
			const bool textMatches = AutomationText(0, pdoc->Length()) == L"a";
			// Backspace's text notification carries its updated selection; its
			// separate UpdateUI is deferred to idle. Left reports selection now.
			if (!(changes == 1 && textSelection.StartCaretPosition == 1 && textSelection.EndCaretPosition == 1 &&
				selections == 1 && lastSelection.StartCaretPosition == 0 && lastSelection.EndCaretPosition == 0 &&
				reentrant == 1 && settledNow && textMatches && sel.MainCaret() == 0))
				throw std::runtime_error("CoreText queued scenario mismatch: changes=" + std::to_string(changes) +
					" selections=" + std::to_string(selections) + " reentrant=" + std::to_string(reentrant) +
					" settled=" + std::to_string(settledNow) + " textMatches=" + std::to_string(textMatches) +
					" caret=" + std::to_string(sel.MainCaret()) + " anchor=" + std::to_string(sel.MainAnchor()) +
					" lock=" + std::to_string(static_cast<unsigned>(_lock)) + " async=" + std::to_string(static_cast<unsigned>(_lockAsync)) +
					" deferred=" + std::to_string(static_cast<unsigned>(_deferredLock)) + " scheduled=" + std::to_string(_textStoreDrainScheduled) +
					" fromNotify=" + std::to_string(_fromNotifyQueue) + " shouldNotify=" + std::to_string(_shouldNotifyTsf) +
					" msgq=" + std::to_string(msgq.size()) + " notifyq=" + std::to_string(notifyq.size()) +
					" processing=" + std::to_string(_processingTextStoreQueues) + " draining=" + std::to_string(_drainingTextStoreQueues) +
					" multiInsert=" + std::to_string(_multiInsert) + " multiCorrect=" + std::to_string(_multiCorrect) +
					" contextCurrent=" + std::to_string(_editContext == context.as<CoreTextEditContext>()) +
					" documentBytes=" + std::to_string(pdoc->Length()) + " documentUnits=" + std::to_string(DocPositionToAcp(pdoc->Length())) +
					" textSelection=[" + std::to_string(textSelection.StartCaretPosition) + "," + std::to_string(textSelection.EndCaretPosition) +
					"] lastSelection=[" + std::to_string(lastSelection.StartCaretPosition) + "," + std::to_string(lastSelection.EndCaretPosition) + "]");
			++scenarios;
			selections = 0;
			{
				TextStoreLockSession outer(*this, READONLY);
				notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([&] {
					require(_fromNotifyQueue, "The reentrant CoreText fixture did not enter a real notification drain.");
					TextStoreLockSession nested(*this, READWRITE);
					require(nested && !_fromNotifyQueue, "A reentrant text-service session inherited application notification origin.");
					NotificationData update{};
					update.nmhdr.code = Notification::UpdateUI;
					update.updated = Update::Selection;
					NotifyParent(update);
					nested.Finish();
					require(_fromNotifyQueue, "A completed reentrant session lost its outer notification origin.");
				}));
				outer.Finish();
			}
			require(selections == 0 && settled(), "Unlocking queued TSF-owned UI updates echoed a selection already known by the service.");
			_tsfCore = false;
			++scenarios;
		}
		// A proposed caret at the requested EOF follows the surviving suffix
		// to the corrected EOF, even when overtype removed a character.
		{
			_tsfCore = false;
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("ab"));
			inOverstrike = true;
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			int notices = 0;
			context->changed = [&](CoreTextRange range, int32_t length, CoreTextRange selection) {
				++notices;
				require(range.StartCaretPosition == 0 && range.EndCaretPosition == 3 && length == 2 &&
					selection.StartCaretPosition == 2 && selection.EndCaretPosition == 2,
					"CoreText overtype did not notify the corrected document length and EOF caret.");
			};
			auto args = winrt::make_self<TextUpdate>();
			args->range = {0, 0}; args->selection = {3, 3}; args->text = L"x";
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			require(notices == 1 && args->result == CoreTextTextUpdatingResult::Succeeded && AutomationText(0, pdoc->Length()) == L"xb" &&
				sel.MainCaret() == 2 && sel.MainAnchor() == 2 && settled(),
				"CoreText overtype did not preserve the requested EOF selection.");
			inOverstrike = false;
			++scenarios;
		}
		for (const auto text : {std::wstring_view(L"\u4f60\u597d"), std::wstring_view(L"\u00e9a"), std::wstring_view(L"\U0001f600a")})
		{
			_tsfCore = false;
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(""));
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			auto args = winrt::make_self<TextUpdate>();
			args->range = {0, 0}; args->selection = {static_cast<int32_t>(text.size()), static_cast<int32_t>(text.size())}; args->text = winrt::hstring{text};
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			require(args->result == CoreTextTextUpdatingResult::Succeeded && AutomationText(0, pdoc->Length()) == text && settled(),
				"A multi-character non-ASCII CoreText commit threw after changing the document.");
			++scenarios;
		}
		// Mixed text defeats the byte=ACP shortcut. The new caret is beyond
		// both the edit gap and a supplementary character.
		{
			_tsfCore = false;
			multipleSelection = additionalSelectionTyping = false;
			const auto text = std::string("\xe4\xb8\xad") + std::string(8192, 'x') + "\xf0\x9f\x98\x80" + std::string(8192, 'y');
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(text.c_str()));
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			auto args = winrt::make_self<TextUpdate>();
			args->range = {6000, 6000}; args->selection = {9000, 9000}; args->text = L"Z";
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			bool midpoint = false;
			require(args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
				pdoc->CharAt(6002) == 'Z' && sel.MainCaret() == 9004 && sel.MainAnchor() == 9004 &&
				AcpToDocPosition(8195, &midpoint) == 8200 && midpoint,
				"Mixed-line CoreText edit lost an ACP boundary across the gap or a surrogate pair.");
			++scenarios;
		}
		// The attachment test above replaced the document. Reapply the host's
		// CR policy on the new document before simulating multiline input.
		WndProc(Message::SetEOLMode, static_cast<uptr_t>(EndOfLine::Cr), 0);
		for (const auto &fixture : std::array<std::array<LONG, 4>, 4>{{{2, 2, 2, 2}, {3, 3, 3, 3}, {4, 6, 3, 5}, {1, 7, 1, 6}}})
		{
			_tsfCore = false;
			multipleSelection = additionalSelectionTyping = false;
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("ab"));
			WndProc(Message::EmptyUndoBuffer, 0, 0);
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			std::array<int32_t, 5> notice{};
			context->changed = [&](CoreTextRange old, int32_t length, CoreTextRange current) {
				notice = {old.StartCaretPosition, old.EndCaretPosition, length, current.StartCaretPosition, current.EndCaretPosition};
			};
			auto args = winrt::make_self<TextUpdate>();
			args->range = {1, 1}; args->selection = {fixture[0], fixture[1]}; args->text = L"x\r\ny\n";
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			if (args->result != CoreTextTextUpdatingResult::Succeeded || !settled() ||
				notice != std::array<int32_t, 5>{0, 7, 6, fixture[2], fixture[3]} ||
				AutomationText(0, pdoc->Length()) != L"ax\ry\rb" || sel.MainAnchor() != fixture[2] || sel.MainCaret() != fixture[3]) {
				throw std::runtime_error("CoreText multiline selection " + std::to_string(fixture[0]) +
					": oldEnd=" + std::to_string(notice[1]) + " length=" + std::to_string(notice[2]) +
					" notified=" + std::to_string(notice[3]) + "," + std::to_string(notice[4]) +
					" actual=" + std::to_string(sel.MainAnchor()) + "," + std::to_string(sel.MainCaret()) +
					" bytes=" + std::to_string(pdoc->Length()) + " settled=" + std::to_string(settled()));
			}
			context->changed = {};
			_tsfCore = false;
			WndProc(Message::Undo, 0, 0);
			require(AutomationText(0, pdoc->Length()) == L"ab", "Multiline CoreText input must undo in one step.");
			++scenarios;
		}
		// Requested start/end, actual start/end. Also cover a midpoint
		// without newline conversion, which only needs a selection notice.
		struct EmojiSelection { bool multiline; LONG start, end, actualStart, actualEnd; };
		for (const auto [multiline, start, end, actualStart, actualEnd] : std::array<EmojiSelection, 6>{{
			{true, 1, 1, 2, 2}, {true, 0, 1, 0, 2}, {true, 1, 4, 2, 3},
			{true, 2, 4, 2, 3}, {false, 1, 2, 2, 2}, {false, 0, 1, 0, 2}}})
		{
			_tsfCore = false;
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(""));
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			int textNotices = 0, selectionNotices = 0;
			CoreTextRange notified{};
			context->changed = [&](CoreTextRange old, int32_t length, CoreTextRange current) {
				++textNotices;
				require(old.StartCaretPosition == 0 && old.EndCaretPosition == 4 && length == 3,
					"CoreText must reconcile the full requested UTF-16 range.");
				notified = current;
			};
			context->selected = [&](CoreTextRange current) { ++selectionNotices; notified = current; };
			auto args = winrt::make_self<TextUpdate>();
			args->range = {0, 0};
			args->selection = {start, end};
			args->text = multiline ? L"\U0001f600\r\n" : L"\U0001f600";
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			// A pending idle UI update must not repeat a midpoint correction.
			if (start == 1 || end == 1) {
				NotifyUpdateUI();
				require(context->layoutNotices == 1, "A corrected selection must preserve the CoreText layout notice.");
			}
			require(args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
				textNotices == (multiline ? 1 : 0) && selectionNotices == (multiline ? 0 : 1) &&
				notified.StartCaretPosition == actualStart && notified.EndCaretPosition == actualEnd &&
				DocPositionToAcp(sel.MainAnchor()) == actualStart && DocPositionToAcp(sel.MainCaret()) == actualEnd &&
				AutomationText(0, pdoc->Length()) == (multiline ? L"\U0001f600\r" : L"\U0001f600"),
				"CoreText must report the applied scalar boundaries after an emoji commit.");
			context->changed = {};
			context->selected = {};
			++scenarios;
		}
		for (const char *source : {"abcd", "a\xf0\x9f\x98\x80" "cd", "ae\xcc\x81" "cd"}) {
			for (const bool partial : {false, true}) {
				_tsfCore = false;
				WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(source));
				SetEmptySelection(1);
				inOverstrike = true;
				auto context = winrt::make_self<EditContext>();
				_editContext = context.as<CoreTextEditContext>();
				_tsfCore = true;
				auto args = winrt::make_self<TextUpdate>();
				const LONG afterC = static_cast<LONG>(DocPositionToAcp(pdoc->Length())) + 3;
				args->range = {1, 1}; args->selection = {partial ? 2L : afterC, partial ? afterC - 1 : afterC}; args->text = L"x\r\ny";
				OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
				inOverstrike = false;
				require(args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
					AutomationText(0, pdoc->Length()) == L"ax\rycd" && sel.MainCaret() == (partial ? 4 : 5) && sel.MainAnchor() == (partial ? 2 : 5),
					"Overtype must map an external CoreText selection through the actual deleted grapheme.");
			}
		}
		struct MultiInput { std::wstring_view text; LONG start, end, anchor, caret; bool mainFirst = false, overtype = false; };
		for (const auto &fixture : std::array{
			MultiInput{L"x\r\ny", 3, 7, 6, 9}, MultiInput{L"x\ry", 3, 6, 6, 9},
			MultiInput{L"x\ny", 3, 6, 6, 9}, MultiInput{L"x\r\ny", 3, 8, 6, 10},
			MultiInput{L"x\r\ny", 8, 8, 10, 10}, MultiInput{L"x\r\ny", 1, 7, 4, 9},
			MultiInput{L"x\r\ny", 1, 8, 1, 10, true}, MultiInput{L"x\ry", 4, 7, 4, 10, true},
			MultiInput{L"x\ry", 4, 6, 4, 6, true}, MultiInput{L"x\ry", 6, 7, 9, 10, true},
			MultiInput{L"x\r\ny", 0, 5, 0, 3, true, true}, MultiInput{L"x\r\ny", 3, 8, 5, 8, false, true},
			MultiInput{L"x\r\ny", 0, 7, 0, 5, true, true}})
		{
			_tsfCore = false;
			resetDocument(true);
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			auto args = winrt::make_self<TextUpdate>();
			if (fixture.mainFirst) WndProc(Message::SetMainSelection, 1, 0);
			const LONG at = fixture.mainFirst ? 0 : 3;
			args->range = {at, at}; args->selection = {fixture.start, fixture.end}; args->text = winrt::hstring{fixture.text};
			inOverstrike = fixture.overtype;
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			inOverstrike = false;
			const auto expectedText = fixture.overtype ? L"x\rya\rx\ryb" : L"x\ryaa\rx\rybb";
			require(args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
				AutomationText(0, pdoc->Length()) == expectedText && sel.MainAnchor() == fixture.anchor && sel.MainCaret() == fixture.caret,
				"CoreText did not shift a normalized selection past the secondary insertion.");
			++scenarios;
		}
		for (const int steps : {0, 1, 2})
		for (const bool erase : {false, true}) {
			const bool collapsed = steps != 0;
			_tsfCore = false;
			resetDocument(true);
			additionalSelectionTyping = false;
			WndProc(Message::SetRectangularSelectionAnchor, 0, 0);
			WndProc(Message::SetRectangularSelectionCaret, 3, 0);
			require(sel.Count() == 2 && sel.MainCaret() == 3, "The IME fixture needs two rectangular row carets.");
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			auto args = winrt::make_self<TextUpdate>();
			BOOL accepted{};
			require(OnStartComposition(nullptr, &accepted) == S_OK && accepted, "Start rectangular preedit.");
			args->range = {3, 3}; args->selection = {collapsed ? 4 : 3, 4}; args->text = L"x";
			inOverstrike = true;
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			inOverstrike = false;
			require(args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
				AutomationText(0, pdoc->Length()) == L"xa\rxb" && sel.Count() == 2 &&
				sel.MainAnchor() == (collapsed ? 4 : 3) && sel.MainCaret() == 4,
				"CoreText must see the primary overtype selection while retaining the other row caret.");
			if (steps == 2) {
				args->range = {4, 4}; args->selection = {5, 5}; args->text = L"p";
				OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
				require(args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
					AutomationText(0, pdoc->Length()) == L"xpa\rxpb" && sel.MainCaret() == 6,
					"Each row must keep the appended preedit.");
			}
			const int nextStart = steps == 2 ? 4 : 3;
			const int nextPosition = erase ? nextStart : nextStart + 1;
			args->range = {nextStart, steps == 2 ? 6 : 4}; args->selection = {nextPosition, nextPosition};
			args->text = winrt::hstring{erase ? L"" : L"y"};
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			require(OnEndComposition(nullptr) == S_OK && !IsComposing(), "Complete rectangular preedit.");
			require(args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
				AutomationText(0, pdoc->Length()) == (erase ? L"a\rb" : L"ya\ryb") &&
				sel.Count() == 2 && sel.MainCaret() == (erase ? 2 : 4),
				"The next preedit must replace the previous text on both rows.");
			++scenarios;
		}
		// A trailing CR puts the end of each preedit at column zero on
		// another row. The next edit still belongs before the original '!'.
		for (const bool mainFirst : {false, true})
		for (const bool selectSeparately : {false, true})
		for (const bool erase : {false, true}) {
			_tsfCore = false;
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("aa!\raa!"));
			// Seed the logical row carets directly. This text-store probe runs
			// before the control has a measured viewport for column hit testing.
			const int at = mainFirst ? 2 : 6;
			const int other = mainFirst ? 6 : 2;
			sel.Clear();
			sel.SetSelection(SelectionRange(other));
			sel.AddSelectionWithoutTrim(SelectionRange(at));
			sel.selType = Selection::SelTypes::thin;
			sel.Rectangular() = SelectionRange(at, other);
			require(sel.Count() == 2 && sel.Empty() && sel.MainCaret() == at && sel.Range(0).caret.Position() == other,
				"Start with two row carets before '!'.");
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			auto args = winrt::make_self<TextUpdate>();
			BOOL accepted{};
			require(OnStartComposition(nullptr, &accepted) == S_OK && accepted, "Start multiline rectangular preedit.");
			args->range = {at, at};
			args->selection = {mainFirst && !selectSeparately ? at : at + 3, at + 3};
			args->text = L"x\r\n";
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			const int start = mainFirst ? 2 : 8;
			require(args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
				AutomationText(0, pdoc->Length()) == L"aax\r!\raax\r!" && sel.MainCaret() == start + 2 &&
				sel.MainAnchor() == (mainFirst && !selectSeparately ? start : start + 2), "Normalize the preedit and retain its main row.");
			if (selectSeparately) {
				auto selection = winrt::make_self<SelectionUpdate>();
				selection->selection = {start, start + 2};
				OnSelectionUpdating(context.as<CoreTextEditContext>(), selection.as<CoreTextSelectionUpdatingEventArgs>());
				require(selection->result == CoreTextSelectionUpdatingResult::Succeeded && settled() &&
					sel.Count() == 2 && sel.MainAnchor() == start && sel.MainCaret() == start + 2,
					"A separate preedit selection must preserve both logical row ranges.");
			}
			args->range = {start, start + 2};
			const int endpoint = erase ? start : start + 1;
			args->selection = {endpoint, endpoint};
			args->text = winrt::hstring{erase ? L"" : L"z"};
			inOverstrike = true;
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			inOverstrike = false;
			require(OnEndComposition(nullptr) == S_OK && !IsComposing(), "End multiline rectangular preedit.");
			const int first = erase ? 2 : 3, second = erase ? 6 : 8;
			require(args->result == CoreTextTextUpdatingResult::Succeeded && settled() &&
				AutomationText(0, pdoc->Length()) == (erase ? L"aa!\raa!" : L"aaz!\raaz!") &&
				sel.Count() == 2 && sel.Empty() && sel.selType == Selection::SelTypes::thin &&
				sel.MainCaret() == (mainFirst ? first : second) && sel.Range(0).caret.Position() == (mainFirst ? second : first),
				"Replacing or clearing a multiline preedit must preserve the logical start and main caret on both rows.");
			++scenarios;
		}
		struct CoreSelectionCase { std::wstring_view text, expected; LONG end; Sci::Position caret; };
		for (const auto &fixture : std::array{
			CoreSelectionCase{L"x", L"xab", 2, 2}, CoreSelectionCase{L"\u00e9", L"\u00e9ab", 2, 3},
			CoreSelectionCase{L"\U0001f600", L"\U0001f600ab", 3, 5}})
		{
			_tsfCore = false;
			multipleSelection = additionalSelectionTyping = false;
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("ab"));
			auto context = winrt::make_self<EditContext>();
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			auto args = winrt::make_self<TextUpdate>();
			args->range = {0, 0}; args->selection = {0, fixture.end}; args->text = winrt::hstring{fixture.text};
			OnTextUpdating(context.as<CoreTextEditContext>(), args.as<CoreTextTextUpdatingEventArgs>());
			require(args->result == CoreTextTextUpdatingResult::Succeeded && AutomationText(0, pdoc->Length()) == fixture.expected &&
				sel.MainCaret() == fixture.caret && sel.MainAnchor() == 0 && settled(),
				"CoreText TextUpdating reversed the active end of its nonempty new selection.");
			auto selection = winrt::make_self<SelectionUpdate>();
			selection->selection = {0, fixture.end};
			OnSelectionUpdating(context.as<CoreTextEditContext>(), selection.as<CoreTextSelectionUpdatingEventArgs>());
			require(selection->result == CoreTextSelectionUpdatingResult::Succeeded && sel.MainCaret() == fixture.caret && sel.MainAnchor() == 0,
				"CoreText text and selection updates disagree about the active selection end.");
			ProcessKeyDownMessage(winrt::Windows::System::VirtualKey::Right, winrt::Windows::System::VirtualKeyModifiers::Shift, false, nullptr);
			require(sel.MainCaret() == fixture.caret + 1 && sel.MainAnchor() == 0 && settled(),
				"Shift+Right did not extend the active end established by CoreText's nonempty text-update selection.");
			++scenarios;
		}
		_tsfCore = false;
		_tfTextStoreACPSink = sink.as<ITextStoreACPSink>();
		WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(""));
		{
			int changes = 0;
			sink->changed = [&](const TS_TEXTCHANGE &) { ++changes; };
			lastKeyDownConsumed = false;
			ProcessCharacterReceivedMessage(0xd800);
			ProcessCharacterReceivedMessage(u'a');
			ProcessCharacterReceivedMessage(0xdc00);
			require(changes == 2 && lastHighSurrogateChar == 0 && AutomationText(0, pdoc->Length()) == L"a\ufffd",
				"An intervening character retained a stale high surrogate or an isolated low half inserted NUL.");
			sink->changed = {};
			++scenarios;
		}
		for (const bool replaceContext : {false, true})
		{
			_tsfCore = false;
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("ab"));
			auto context = winrt::make_self<EditContext>();
			auto nextContext = winrt::make_self<EditContext>();
			int originalNotices = 0, replacementNotices = 0, swaps = 0;
			context->changed = [&](CoreTextRange, int32_t, CoreTextRange) { ++originalNotices; };
			nextContext->changed = [&](CoreTextRange, int32_t, CoreTextRange) { ++replacementNotices; };
			_editContext = context.as<CoreTextEditContext>();
			_tsfCore = true;
			using WndProcFunction = decltype(_wndProc);
			struct RestoreCallback { WndProcFunction &current, previous; ~RestoreCallback() { current = std::move(previous); } } callback{_wndProc, _wndProc};
			_wndProc = [&](auto const &, UINT message, WPARAM, LPARAM) -> LRESULT {
				if (message == WM_NOTIFY && swaps == 0) {
					++swaps;
					if (replaceContext) _editContext = nextContext.as<CoreTextEditContext>();
					else OnSetDocPointer(0, 0);
				}
				return 0;
			};
			NotificationData notification{};
			notification.nmhdr.code = Notification::Modified;
			notification.modificationType = ModificationFlags::InsertText;
			ProcessNotifyMessage(0, notification, true, {{0, 0, 1}, 1, true});
			require(swaps == 1 && replacementNotices == 0 && originalNotices == (replaceContext ? 0 : 1),
				"A synchronous app notification sent stale text offsets to a replacement document or CoreText context.");
			_tsfCore = false;
			++scenarios;
		}
		for (const auto raw : {std::string_view("\xc0" "a", 2), std::string_view("\xe0" "a", 2)})
		{
			WndProc(Message::SetCodePage, CpUtf8, 0);
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(""));
			int first = -1;
			using WndProcFunction = decltype(_wndProc);
			struct RestoreCallback { WndProcFunction &current, previous; ~RestoreCallback() { current = std::move(previous); } } callback{_wndProc, _wndProc};
			_wndProc = [&, previous = callback.previous](auto const &owner, UINT message, WPARAM wParam, LPARAM lParam) -> LRESULT {
				if (message == WM_NOTIFY) {
					const auto notification = reinterpret_cast<const NotificationData *>(lParam);
					if (notification->nmhdr.code == Notification::CharAdded) first = notification->ch;
				}
				return previous ? previous(owner, message, wParam, lParam) : 0;
			};
			InsertCharacter(raw, CharacterSource::DirectInput);
			std::string actual(raw.size(), '\0');
			pdoc->GetCharRange(actual.data(), 0, pdoc->Length());
			require(first == static_cast<unsigned char>(raw[0]) && actual == raw,
				"A malformed first byte was decoded past its one-byte boundary or changed the CharAdded byte policy.");
			++scenarios;
		}
		return scenarios;
	}

	winrt::Windows::Foundation::IAsyncAction ScintillaWinUI::ProbeRetireWaitingForUnlock(
		std::function<winrt::Windows::Foundation::IAsyncAction()> wait, std::function<void()> retire)
	{
		auto lifetime = get_strong();
		TextStoreLockSession session(*this, READWRITE);
		if (!session) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		auto pending = wait(); // Suspends in the actual lock-wait loop.
		if (pending.Status() != winrt::Windows::Foundation::AsyncStatus::Started) winrt::throw_hresult(E_FAIL);
		retire();
		co_await pending; // RO_E_CLOSED is raised on the still-live owning thread.
	}

	sptr_t ScintillaWinUI::ProbeTextStoreOutputs()
	{
		const auto require = [](bool valid, const char *message) { if (!valid) throw std::runtime_error(message); };
		if (_idleFinalized || _lock != NONE) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		const auto store = get_strong().as<ITextStoreACP2>();
		WndProc(Message::SetCodePage, CpUtf8, 0);
		WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("abc"));
		WndProc(Message::SetSel, 1, 2);
		const auto revision = _documentRevision;
		// Fail the insertion reservation through the same entry points as
		// paste, direct input, overtype and Enter. None may commit just the deletion.
		const auto undo = pdoc->UndoCurrent();
		for (int mode : {0, 1, 2, 3}) {
			const bool overtype = mode == 2;
			WndProc(Message::SetSel, 1, overtype ? 1 : 2);
			struct Restore {
				bool &overstrike;
				bool previous;
				~Restore() { overstrike = previous; FailStyleAllocationForTesting(0); }
			} restore{inOverstrike, inOverstrike};
			inOverstrike = overtype;
			FailStyleAllocationForTesting(9);
			bool failed = false;
			try {
				if (mode == 0) PasteText(L"X");
				else if (mode == 3) NewLine();
				else InsertCharacter("X", CharacterSource::DirectInput);
			} catch (const std::bad_alloc &) { failed = true; }
			require(failed && _documentRevision == revision && pdoc->UndoCurrent() == undo &&
				AutomationText(0, pdoc->Length()) == L"abc" && sel.MainAnchor() == 1 && sel.MainCaret() == (overtype ? 1 : 2),
				"A failed replacement lost text, selection or undo history.");
		}
		WndProc(Message::SetSel, 1, 2);
		LONG begin = 7, end = 7;
		TS_TEXTCHANGE change{7, 7, 7};
		require(store->InsertTextAtSelection(TS_IAS_QUERYONLY, nullptr, 0, &begin, &end, nullptr) == TS_E_NOLOCK && !begin && !end,
			"A query-only insertion accepted access without a document read lock.");
		{
			TextStoreLockSession read(*this, READONLY);
			pdoc->SetReadOnly(true);
			struct RestoreReadOnly { Document &doc; ~RestoreReadOnly() { doc.SetReadOnly(false); } } restore{*pdoc};
			require(store->InsertTextAtSelection(TS_IAS_QUERYONLY, nullptr, 0, &begin, &end, nullptr) == S_OK && begin == 1 && end == 2,
				"A query-only insertion requires no writable document or TS_TEXTCHANGE output.");
			require(store->InsertTextAtSelection(TS_IAS_QUERYONLY | TS_IAS_NOQUERY, nullptr, 0, &begin, &end, nullptr) == E_INVALIDARG && !begin && !end,
				"The mutually exclusive TSF insertion flags were accepted.");
			require(_documentRevision == revision && AutomationText(0, pdoc->Length()) == L"abc" && sel.MainCaret() == 2 && sel.MainAnchor() == 1,
				"A query-only insertion changed document or selection state.");
			std::array<WCHAR, 8> text{};
			TS_RUNINFO run{};
			ULONG plain = 7, runs = 7;
			LONG next = 7;
			require(store->GetText(999, -1, text.data(), text.size(), &plain, &run, 1, &runs, &next) == TS_E_INVALIDPOS && !plain && !runs && !next,
				"An invalid nonzero GetText start published failure metadata.");
			struct RestoreFault { uint8_t &value; ~RestoreFault() { value = 0; } } fault{_textStoreFault};
			for (const auto failure : {uint8_t{14}, uint8_t{15}, uint8_t{18}}) {
				_textStoreFault = failure;
				plain = runs = 7; next = 7;
				require(store->GetText(1, -1, text.data(), text.size(), &plain, &run, 1, &runs, &next) ==
					(failure == 14 ? E_OUTOFMEMORY : E_ABORT) && !plain && !runs && !next,
					"A raw GetText failure published partial count, run or next metadata.");
			}
			_textStoreFault = 0;
			require(store->GetText(1, -1, text.data(), text.size(), &plain, &run, 1, &runs, &next) == S_OK &&
				plain == 2 && runs == 1 && next == 3 && std::wstring_view(text.data(), plain) == L"bc",
				"A successful raw GetText failed to publish its final metadata.");
		}
		{
			TextStoreLockSession write(*this, READWRITE);
			struct RestoreFault { uint8_t &value; ~RestoreFault() { value = 0; } } fault{_textStoreFault};
			_textStoreFault = 22;
			require(store->SetText(0, 1, 2, L"\u4e2d", 1, &change) == TS_E_INVALIDPOS &&
				store->SetText(0, 0, 1, L"\u4e2d", 1, &change) == TS_E_INVALIDPOS &&
				_documentRevision == revision && AutomationText(0, pdoc->Length()) == L"abc" &&
				sel.MainCaret() == 2 && sel.MainAnchor() == 1,
				"A UTF-16 replacement that exceeds the UTF-8 byte limit deleted its selection.");
			sel.selType = Selection::SelTypes::rectangle;
			sel.Rectangular() = sel.RangeMain();
			require(store->SetText(0, 0, 2, L"\u4e2d", 1, &change) == TS_E_INVALIDPOS &&
				_documentRevision == revision && sel.MainCaret() == 2 && sel.MainAnchor() == 1,
				"A one-row rectangle must not reuse bytes outside its selected columns.");
			sel.selType = Selection::SelTypes::stream;
			WndProc(Message::SetSel, 1, 1);
			_textStoreFault = 3;
			begin = end = 7; change = {7, 7, 7};
			require(store->InsertTextAtSelection(0, L"x", 1, &begin, &end, &change) == E_ABORT && !begin && !end &&
				!change.acpStart && !change.acpOldEnd && !change.acpNewEnd && AutomationText(0, pdoc->Length()) == L"axbc",
				"An insertion failure must clear metadata while retaining its already committed document edit.");
			_textStoreFault = 0;
			require(store->InsertTextAtSelection(TS_IAS_NOQUERY, L"", 0, nullptr, nullptr, &change) == S_OK,
				"An empty text span remains a valid zero-length insertion.");
			_textStoreFault = 22;
			const bool previous = inOverstrike;
			inOverstrike = true;
			const auto hr = store->SetText(0, 2, 2, L"\u00e9", 1, &change);
			inOverstrike = previous;
			require(hr == S_OK && AutomationText(0, pdoc->Length()) == L"ax\u00e9c",
				"Overtyping one ASCII byte must allow two UTF-8 bytes with one byte to spare.");
		}
		return 1;
	}

	sptr_t ScintillaWinUI::ProbeTextStorePostReview(sptr_t mode)
	{
		const auto require = [](bool valid, const char *message) { if (!valid) throw std::runtime_error(message); };
		const auto store = get_strong().as<ITextStoreACP2>();

        if (mode == 13)
        {
            using namespace TextStoreProbe;
            using namespace winrt::Windows::UI::Text::Core;
            require(!_idleFinalized && !_journal && !_readLeases && _lock == NONE && !IsComposing(),
                "Focus-callback admission requires an isolated live editor.");
            const auto release = [](Document *document) { document->Release(); };
            pdoc->AddRef();
            std::unique_ptr<Document, decltype(release)> original(pdoc, release);
            using Callback = decltype(_wndProc);
            struct Restore {
                ScintillaWinUI &view; Document *document; Callback callback;
                CoreTextEditContext context; bool core, focused;
                ~Restore() noexcept {
                    view._wndProc = std::move(callback); view._compositionCount = 0;
                    if (view._readLeases) view.ReleaseReadLease();
                    view._tsfCore = false;
                    try { view.OnSetDocPointer(0, reinterpret_cast<sptr_t>(document->AsDocumentEditable())); } catch (...) {}
                    view._editContext = context; view._tsfCore = core; view.hasFocus = focused;
                }
            } restore{*this, original.get(), _wndProc, _editContext, _tsfCore, hasFocus};
            auto context = winrt::make_self<EditContext>();
            const auto invoke = [&](Message message, uptr_t wParam, sptr_t lParam) {
                HRESULT failure = S_OK;
                try { WndProc(message, wParam, lParam); } catch (...) { failure = winrt::to_hresult(); }
                return failure;
            };
            for (const auto message : {Message::SetDocPointer, Message::SetUndoCollection, Message::EmptyUndoBuffer,
                Message::SetUndoCurrent, Message::SetUndoTentative, Message::ClearAll, Message::SetText})
            {
                _tsfCore = false; _wndProc = restore.callback;
                WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("old"));
                auto incoming = std::make_unique<Document>(DocumentOption::Default);
                incoming->AddRef();
                std::unique_ptr<Document, decltype(release)> incomingOwner(incoming.release(), release);
                const auto old = pdoc;
                const auto actions = pdoc->UndoActions(), current = pdoc->UndoCurrent(), tentative = pdoc->UndoTentative();
                const auto collecting = pdoc->IsCollectingUndo();
                int callbacks = 0;
                _wndProc = [&](auto const &, UINT id, WPARAM, LPARAM data) -> LRESULT {
                    if (id == WM_NOTIFY && reinterpret_cast<const NotificationData *>(data)->nmhdr.code == Notification::FocusOut && callbacks++ == 0)
                        AcquireReadLease();
                    return 0;
                };
                _editContext = context.as<CoreTextEditContext>(); _tsfCore = true; _compositionCount = 1; hasFocus = true;
                const auto argument = message == Message::SetDocPointer ? reinterpret_cast<sptr_t>(incomingOwner->AsDocumentEditable()) :
                    message == Message::SetText ? reinterpret_cast<sptr_t>("new") : 0;
                require(invoke(message, 0, argument) == E_ILLEGAL_METHOD_CALL && callbacks == 1 && pdoc == old &&
                    AutomationText(0, pdoc->Length()) == L"old" && pdoc->UndoActions() == actions && pdoc->UndoCurrent() == current &&
                    pdoc->UndoTentative() == tentative && pdoc->IsCollectingUndo() == collecting &&
                    incomingOwner->LineCharacterIndex() == LineCharacterIndexType::None && !_settingDocumentPointer && !_committingDocumentPointer,
                    "A focus callback's read lease was bypassed or left document/index/undo/transaction state changed.");
                ReleaseReadLease(); _tsfCore = false; _wndProc = restore.callback;
                // An aborted preflight cannot leave an admission gate behind.
                OnSetDocPointer(0, reinterpret_cast<sptr_t>(incomingOwner->AsDocumentEditable()));
                OnSetDocPointer(0, reinterpret_cast<sptr_t>(old->AsDocumentEditable()));
            }
            // A focus callback can switch documents for ordinary destructive commands;
            // the outer command must not apply its captured intent to the replacement.
            _tsfCore = false; WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("old"));
            auto replacement = std::make_unique<Document>(DocumentOption::Default);
            replacement->AddRef(); replacement->InsertString(0, "replacement");
            std::unique_ptr<Document, decltype(release)> replacementOwner(replacement.release(), release);
            int swaps = 0;
            _wndProc = [&](auto const &, UINT id, WPARAM, LPARAM data) -> LRESULT {
                if (id == WM_NOTIFY && reinterpret_cast<const NotificationData *>(data)->nmhdr.code == Notification::FocusOut && swaps++ == 0)
                    OnSetDocPointer(0, reinterpret_cast<sptr_t>(replacementOwner->AsDocumentEditable()));
                return 0;
            };
            _editContext = context.as<CoreTextEditContext>(); _tsfCore = true; _compositionCount = 1; hasFocus = true;
            require(invoke(Message::SetText, 0, reinterpret_cast<sptr_t>("stale")) == E_ILLEGAL_METHOD_CALL && swaps == 1 &&
                pdoc == replacementOwner.get() && AutomationText(0, pdoc->Length()) == L"replacement" && !_settingDocumentPointer && !_committingDocumentPointer,
                "A destructive command continued on a replacement document after its focus callback.");
            _tsfCore = false; _wndProc = restore.callback;
            OnSetDocPointer(0, reinterpret_cast<sptr_t>(original->AsDocumentEditable()));
            struct RestoreSink { ScintillaWinUI &view; winrt::com_ptr<ITextStoreACPSink> sink; DWORD mask;
                ~RestoreSink() { view._tfTextStoreACPSink = sink; view._textStoreSinkMask = mask; }
            } oldSink{*this, _tfTextStoreACPSink, _textStoreSinkMask};
            auto sink = winrt::make_self<TextStoreProbeSink>();
            int textChanges = 0, selections = 0;
            sink->changed = [&](const TS_TEXTCHANGE &) {
                require(!_settingDocumentPointer && !_committingDocumentPointer, "Success notifications retain the attachment transaction gate.");
                if (++textChanges == 1) OnSetDocPointer(0, 0);
            };
            sink->selected = [&] { ++selections; };
            _tfTextStoreACPSink = sink.as<ITextStoreACPSink>();
            _textStoreSinkMask = TS_AS_TEXT_CHANGE | TS_AS_SEL_CHANGE;
            OnSetDocPointer(0, reinterpret_cast<sptr_t>(replacementOwner->AsDocumentEditable()));
            require(textChanges == 2 && selections == 1 && pdoc != replacementOwner.get(),
                "A post-success TSF text callback sent a stale outer selection notification after reattachment.");
            return 1;
        }
		if (mode == 11 || mode == 12)
		{
			require(!_idleFinalized && !_journal && _lock == NONE && !_readLeases && msgq.empty() && notifyq.empty() && !_textStoreDrainScheduled,
				"The attachment/buffer regression requires an isolated unlocked editor.");
			const auto release = [](Document *document) { document->Release(); };
			const auto makeDocument = [&](std::string_view text) {
				auto document = std::make_unique<Document>(DocumentOption::Default);
				document->InsertString(0, text);
				document->AddRef();
				return std::unique_ptr<Document, decltype(release)>(document.release(), release);
			};
			pdoc->AddRef();
			std::unique_ptr<Document, decltype(release)> original(pdoc, release);
			struct RestoreDocument { ScintillaWinUI &view; Document *document;
				~RestoreDocument() noexcept { view._textStoreFault = 0; try { view.OnSetDocPointer(0, reinterpret_cast<sptr_t>(document->AsDocumentEditable())); } catch (...) {} }
			} restore{*this, original.get()};
			if (mode == 11)
			{
				for (const bool fresh : {false, true}) for (const bool paused : {false, true})
				{
					auto previous = makeDocument("old document");
					OnSetDocPointer(0, reinterpret_cast<sptr_t>(previous->AsDocumentEditable()));
					SetSyntaxLexer(L"json", {}, {}, {});
					require(static_cast<bool>(_syntaxState), "The attachment failure fixture needs real syntax state for its old document.");
					if (paused) PauseSyntaxForMemory();
					_documentSequence = 47;
					_viewportRestore = {0, -1, 0};
					auto incoming = makeDocument("a\xf0\x9f\x98\x80\r\nb");
					incoming->SetUndoCollection(false);
					const auto revision = _documentRevision, attachment = _documentAttachmentGeneration;
					_textStoreFault = 21;
					HRESULT failure = S_OK;
					try { OnSetDocPointer(0, fresh ? 0 : reinterpret_cast<sptr_t>(incoming->AsDocumentEditable())); }
					catch (...) { failure = winrt::to_hresult(); }
					require(failure == E_ABORT && pdoc != previous.get() && (fresh || pdoc == incoming.get()) &&
						previous->LineCharacterIndex() == LineCharacterIndexType::None &&
						FlagSet(pdoc->LineCharacterIndex(), LineCharacterIndexType::Utf16) && pdoc->IsCollectingUndo() &&
						!_syntaxState && !_syntaxMemoryPaused && !_viewportRestore && !_displayViewport && !_horizontalViewport &&
						_documentRevision == revision + 1 && _documentAttachmentGeneration == attachment + 1 && _documentSequence == 0,
						"A post-commit scrollbar failure left attachment indexes, syntax, viewports, undo or document versions unreconciled.");
					require(DocPositionToAcp(pdoc->Length()) == (fresh ? 0 : 6), "A failed attachment left an unusable actual UTF-16 ACP index.");
					pdoc->AddRef();
					std::unique_ptr<Document, decltype(release)> failed(pdoc, release);
					OnSetDocPointer(0, reinterpret_cast<sptr_t>(original->AsDocumentEditable()));
					require(failed->LineCharacterIndex() == LineCharacterIndexType::None,
						"Detaching a failed-but-committed attachment leaked an extra native UTF-16 index reference.");
				}
				return 1;
			}
			auto temporary = makeDocument("abcd");
			OnSetDocPointer(0, reinterpret_cast<sptr_t>(temporary->AsDocumentEditable()));
			pdoc->StartStyling(0); pdoc->SetStyleFor(4, 3);
			std::array<char, 64> bytes{};
			const auto untouched = [&] { return std::all_of(bytes.begin(), bytes.end(), [](char value) { return value == 'Z'; }); };
			TextRangeFull range{{3, 1}, bytes.data() + 8};
			bytes.fill('Z');
			require(WndProc(Message::GetTextRangeFull, 0, reinterpret_cast<sptr_t>(&range)) == 0 && untouched(),
				"A reversed raw text range wrote before the supplied buffer.");
			range.chrg = {-1, 2}; bytes.fill('Z');
			require(WndProc(Message::GetTextRangeFull, 0, reinterpret_cast<sptr_t>(&range)) == 0 && untouched(),
				"A negative text start was accepted as a document range.");
			range.chrg = {1, -1}; bytes.fill('Z');
			require(WndProc(Message::GetTextRangeFull, 0, reinterpret_cast<sptr_t>(&range)) == 3 &&
				std::string_view(bytes.data() + 8, 4) == std::string_view("bcd\0", 4) && bytes[7] == 'Z' && bytes[12] == 'Z',
				"The raw text range lost its -1 end sentinel, terminator or buffer bounds.");
			range.chrg = {-1, 2}; bytes.fill('Z');
			const std::array<char, 8> expected{0, 0, 'a', 3, 'b', 3, 0, 0};
			require(WndProc(Message::GetStyledTextFull, 0, reinterpret_cast<sptr_t>(&range)) == 6 &&
				std::equal(expected.begin(), expected.end(), bytes.begin() + 8) && bytes[7] == 'Z' && bytes[16] == 'Z',
				"Styled ranges must retain documented out-of-document zero cells and two trailing NULs.");
			range.chrg = {3, 1}; bytes.fill('Z');
			require(WndProc(Message::GetStyledTextFull, 0, reinterpret_cast<sptr_t>(&range)) == 0 && bytes[8] == 0 && bytes[9] == 0 && bytes[7] == 'Z' && bytes[10] == 'Z',
				"A reversed styled range changed its existing empty-result two-NUL behavior.");
			range = {{0, 2}, nullptr};
			require(WndProc(Message::GetStyledTextFull, 0, reinterpret_cast<sptr_t>(&range)) == 0 &&
				WndProc(Message::GetTextRangeFull, 0, reinterpret_cast<sptr_t>(&range)) == 0, "A raw range dereferenced its null embedded buffer.");
			const auto gap = pdoc->GapPosition();
			for (const auto request : std::array<std::pair<Sci::Position, Sci::Position>, 5>{{{-1, 10}, {0, -1}, {3, 2}, {5, 0}, {std::numeric_limits<Sci::Position>::max(), 1}}})
				require(WndProc(Message::GetRangePointer, static_cast<uptr_t>(request.first), request.second) == 0 && pdoc->GapPosition() == gap,
					"An invalid range pointer request moved the document gap or returned an out-of-bounds pointer.");
			const auto pointer = WndProc(Message::GetRangePointer, 1, 2);
			require(pointer && std::string_view(reinterpret_cast<const char *>(pointer), 2) == "bc", "A valid range pointer lost its exact requested bytes.");
			require(!pdoc->DeleteChars(std::numeric_limits<Sci::Position>::max(), 1) &&
				!pdoc->DeleteChars(1, std::numeric_limits<Sci::Position>::max()) && pdoc->Length() == 4,
				"Extreme deletion ranges overflowed instead of preserving the small document.");
			return 1;
		}
		if (mode == 10)
		{
			require(!_idleFinalized && _lock == NONE && msgq.empty() && notifyq.empty() && !_textStoreDrainScheduled,
				"The returned-insertion/index lifecycle fixture needs an unlocked isolated editor.");
			struct RestoreSelections { ScintillaWinUI &view; bool multiple, additional;
				~RestoreSelections() { view.multipleSelection = multiple; view.additionalSelectionTyping = additional; }
			} selectionPolicy{*this, multipleSelection, additionalSelectionTyping};
			multipleSelection = additionalSelectionTyping = true;
			for (const auto source : {"aa\r", "aa\rbb"})
			{
				WndProc(Message::SetCodePage, CpUtf8, 0);
				WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(source));
				WndProc(Message::SetSelection, 3, 3);
				WndProc(Message::AddSelection, 0, 0);
				WndProc(Message::SetMainSelection, 0, 0);
				TextStoreLockSession write(*this, READWRITE);
				LONG start = -1, end = -1;
				TS_TEXTCHANGE change{};
				require(store->InsertTextAtSelection(0, L"X", 1, &start, &end, &change) == S_OK && start == 4 && end == 5,
					"The actual multi-caret insertion did not publish its shifted main endpoints.");
				TS_SELECTION_ACP echo{start, end, {TS_AE_END, FALSE}};
				require(!_multiInsert && !_multiCorrect && store->SetSelection(1, &echo) == S_OK &&
					DocPositionToAcp(sel.RangeMain().Start().Position()) == 4 && DocPositionToAcp(sel.RangeMain().End().Position()) == 5 &&
					AutomationText(sel.RangeMain().Start().Position(), sel.RangeMain().End().Position()) == L"X",
					"A same-lock selection echo double-shifted the insertion endpoints at EOF or before trailing text.");
				write.Finish();
			}
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("aa\rbb"));
			WndProc(Message::SetSelection, 3, 3);
			WndProc(Message::AddSelection, 0, 0);
			WndProc(Message::SetMainSelection, 0, 0);
			{
				TextStoreLockSession write(*this, READWRITE);
				TS_TEXTCHANGE change{};
				LONG start = -1, end = -1;
				require(store->SetText(0, 3, 3, L"X", 1, &change) == S_OK && _multiCorrect != 0,
					"The SetText counterexample must still arm its distinct unadjusted echo protocol.");
				require(store->InsertTextAtSelection(0, L"Y", 1, &start, &end, &change) == S_OK && start == 6 && end == 7 && !_multiInsert && !_multiCorrect,
					"A real insertion retained the previous SetText echo correction.");
				TS_SELECTION_ACP echo{start, end, {TS_AE_END, FALSE}};
				require(store->SetSelection(1, &echo) == S_OK && AutomationText(sel.RangeMain().Start().Position(), sel.RangeMain().End().Position()) == L"Y",
					"Returned insertion endpoints inherited an earlier SetText correction.");
				write.Finish();
			}
			WndProc(Message::SetCodePage, 932, 0);
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("abc"));
			WndProc(Message::DeleteRange, 1, 1);
			WndProc(Message::SetCodePage, CpUtf8, 0);
			{
				TextStoreLockSession read(*this, READONLY);
				LONG end = -1; std::wstring text;
				require(store->GetEndACP(&end) == S_OK && end == 2 && ReadTextRange(0, end, text) && text == L"ac",
					"A temporary legacy-codepage partial delete left the actual WinUI ACP end stale.");
				read.Finish();
			}
			Document *previous = pdoc;
			previous->AddRef();
			auto release = [](Document *document) { document->Release(); };
			std::unique_ptr<Document, decltype(release)> previousReference(previous, release);
			auto *legacy = new Document(DocumentOption::Default);
			legacy->AddRef();
			std::unique_ptr<Document, decltype(release)> legacyReference(legacy, release);
			struct RestoreDocument { ScintillaWinUI &view; Document *previous;
				~RestoreDocument() noexcept { try { view.OnSetDocPointer(0, reinterpret_cast<sptr_t>(previous->AsDocumentEditable())); } catch (...) {} }
			} restoreDocument{*this, previous};
			legacy->SetDBCSCodePage(932);
			legacy->InsertString(0, "a\nb");
			for (int attach = 0; attach < 2; ++attach)
			{
				OnSetDocPointer(0, reinterpret_cast<sptr_t>(legacy->AsDocumentEditable()));
				WndProc(Message::SetCodePage, CpUtf8, 0);
				{
					TextStoreLockSession read(*this, READONLY);
					LONG end = -1; std::wstring text;
					require(FlagSet(legacy->LineCharacterIndex(), LineCharacterIndexType::Utf16) && store->GetEndACP(&end) == S_OK &&
						end == 3 && ReadTextRange(0, end, text) && text == L"a\nb",
						"A legacy-born attached document did not acquire/reacquire a usable multiline ACP index.");
					read.Finish();
				}
				OnSetDocPointer(0, reinterpret_cast<sptr_t>(previous->AsDocumentEditable()));
				require(legacy->LineCharacterIndex() == LineCharacterIndexType::None,
					"Detaching a document retained or underflowed its one native index request.");
			}
			return 1;
		}
		if (mode == 9)
		{
			require(!_idleFinalized && _lock == NONE && msgq.empty() && notifyq.empty() &&
				!_textStoreDrainScheduled && _deferredLock == NONE && !_textStoreReadonlyProbe && !_textStoreDeferredProbe,
				"The grant-result fixture requires an isolated unlocked editor.");
			struct RestoreGrant
			{
				ScintillaWinUI &owner;
				winrt::com_ptr<ITextStoreACPSink> sink;
				winrt::com_ptr<IUnknown> identity;
				DWORD mask;
				~RestoreGrant() noexcept {
					owner._textStoreFault = 0;
					try { owner._textStoreQueueTimer.Stop(); } catch (...) {}
					owner._textStoreQueueTickRevoker.revoke();
					while (!owner.msgq.empty()) owner.msgq.pop();
					while (!owner.notifyq.empty()) owner.notifyq.pop();
					owner._textStoreDrainScheduled = false;
					owner._lock = owner._lockAsync = owner._deferredLock = NONE;
					owner._activeTextStoreSinkGeneration = 0;
					owner._tfTextStoreACPSink = sink; owner._sinkUnk = identity;
					owner._textStoreSinkMask = mask; ++owner._textStoreSinkGeneration;
				}
			} restore{*this, _tfTextStoreACPSink, _sinkUnk, _textStoreSinkMask};
			const auto sink = winrt::make_self<TextStoreProbeSink>();
			_tfTextStoreACPSink = sink.as<ITextStoreACPSink>(); _sinkUnk = sink.as<IUnknown>();
			_textStoreSinkMask = TS_AS_ALL_SINKS; ++_textStoreSinkGeneration;
			unsigned int grants = 0, queued = 0;
			sink->granted = [&](DWORD) { ++grants; return S_FALSE; };
			HRESULT result = E_FAIL;
			require(store->RequestLock(TS_LF_READ | TS_LF_SYNC, &result) == S_OK && result == S_FALSE && grants == 1,
				"A successful lock did not publish its actual callback HRESULT after cleanup.");
			for (const uint8_t fault : {uint8_t{19}, uint8_t{20}})
			{
				sink->granted = [&](DWORD) {
					++grants;
					notifyq.push(std::make_unique<TextStoreQueueProbeMessage>([&] { ++queued; }));
					return S_OK;
				};
				_textStoreFault = fault; result = S_OK;
				const HRESULT status = store->RequestLock(TS_LF_READ | TS_LF_SYNC, &result);
				_textStoreFault = 0;
				require(status == (fault == 19 ? E_ABORT : E_OUTOFMEMORY) && result == E_FAIL &&
					_lock == NONE && !_requestLockDepth && !_textStoreDrainScheduled && notifyq.size() == 1,
					"A post-grant queue Start failure advertised a successful session or retained its lock.");
				ProcessQueues();
				require(notifyq.empty() && msgq.empty() && queued == fault - 18U,
					"A failed post-grant preparation lost or duplicated its retained application notification.");
			}
			require(grants == 3 && queued == 2, "The grant-result probe repeated a delivered callback.");
			return 1;
		}
		if (mode == 8)
		{
			if (const auto state = std::exchange(_textStoreReadonlyProbe, nullptr))
			{
				try { _textStoreQueueTimer.Stop(); } catch (...) {}
				_textStoreQueueTickRevoker.revoke();
				while (!msgq.empty()) msgq.pop();
				while (!notifyq.empty()) notifyq.pop();
				_lock = _lockAsync = _deferredLock = NONE;
				_activeTextStoreSinkGeneration = 0;
				_textStoreDrainScheduled = false;
				_wndProc = std::move(state->previousCallback);
				pdoc->SetReadOnly(false);
				pdoc->TentativeUndo();
				pdoc->SetReadOnly(state->previousReadonly);
				_tfTextStoreACPSink = state->previousSink;
				_sinkUnk = state->previousIdentity;
				_textStoreSinkMask = state->previousMask;
				++_textStoreSinkGeneration;
				_tsfCore = state->previousCore;
				_shouldNotifyTsf = state->previousNotify;
			}
			return 1;
		}
		if (mode == 7)
		{
			const auto state = _textStoreReadonlyProbe;
			require(static_cast<bool>(state), "The read-only tentative timer fixture was not armed.");
			require(state->readonlyAttempts == 0 && state->grants <= 1,
				"A read-only tentative group retried undo or granted the accepted lock more than once.");
			if (!state->grants || _textStoreDrainScheduled) return 0;
			require(state->grants == 1 && state->queued == 1 && state->grantOutsideRequest && state->writeRejected &&
				_lock == NONE && _deferredLock == NONE && !_textStoreQueueTimer.IsEnabled() &&
				pdoc->IsReadOnly() && pdoc->TentativeActive() && state->revision == _documentRevision &&
				state->text == AutomationText(0, pdoc->Length()),
				"The actual timer failed to settle its read-only tentative write grant without changing the document.");
			return 1;
		}
		require(!_idleFinalized && _lock == NONE && msgq.empty() && notifyq.empty() &&
			!_textStoreDrainScheduled && _deferredLock == NONE && !_readLeases && !pdoc->TentativeActive() &&
			!_textStoreReadonlyProbe && !_textStoreDeferredProbe,
			"The post-review TSF fixture needs an isolated unlocked editor.");
		if (mode == 6)
		{
			const auto state = std::make_shared<TextStoreReadonlyProbe>();
			state->previousSink = _tfTextStoreACPSink;
			state->previousIdentity = _sinkUnk;
			state->previousMask = _textStoreSinkMask;
			state->previousCore = _tsfCore;
			state->previousReadonly = pdoc->IsReadOnly();
			state->previousNotify = _shouldNotifyTsf;
			state->previousCallback = _wndProc;
			_textStoreReadonlyProbe = state;
			_tsfCore = false;
			_shouldNotifyTsf = false;
			pdoc->SetReadOnly(false);
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("abc"));
			pdoc->TentativeStart();
			WndProc(Message::AddText, 1, reinterpret_cast<sptr_t>("t"));
			pdoc->SetReadOnly(true);
			state->revision = _documentRevision;
			state->text = AutomationText(0, pdoc->Length());
			_wndProc = [weak = std::weak_ptr<TextStoreReadonlyProbe>{state}, previous = _wndProc](auto const &owner, UINT message, WPARAM wParam, LPARAM data) -> LRESULT {
				if (const auto current = weak.lock(); current && message == WM_NOTIFY && data &&
					reinterpret_cast<NotificationData *>(data)->nmhdr.code == Notification::ModifyAttemptRO) ++current->readonlyAttempts;
				return previous ? previous(owner, message, wParam, data) : 0;
			};
			const auto sink = winrt::make_self<TextStoreProbeSink>();
			sink->granted = [weak = get_weak(), current = std::weak_ptr<TextStoreReadonlyProbe>{state}](DWORD flags) -> HRESULT {
				const auto self = weak.get();
				const auto probe = current.lock();
				if (!self || !probe) return RO_E_CLOSED;
				++probe->grants;
				probe->grantOutsideRequest = !self->_requestLockDepth && flags == TS_LF_READWRITE && self->_lock == READWRITE;
				TS_TEXTCHANGE change{7, 7, 7};
				probe->writeRejected = self->SetText(0, 0, 0, L"x", 1, &change) == TS_E_READONLY &&
					!change.acpStart && !change.acpOldEnd && !change.acpNewEnd;
				return S_OK;
			};
			_tfTextStoreACPSink = sink.as<ITextStoreACPSink>();
			_sinkUnk = sink.as<IUnknown>();
			_textStoreSinkMask = TS_AS_ALL_SINKS;
			++_textStoreSinkGeneration;
			HRESULT session = E_FAIL;
			require(store->RequestLock(TS_LF_READWRITE | TS_LF_SYNC, &session) == S_OK && session == S_OK &&
				state->grants == 1 && state->writeRejected && state->readonlyAttempts == 0 && !_textStoreDrainScheduled,
				"Read-only tentative state incorrectly forced an otherwise synchronous raw write lock into undo preparation.");
			state->grants = 0;
			state->grantOutsideRequest = state->writeRejected = false;
			// Pending application work forces the real asynchronous timer path.
			msgq.push(std::make_unique<TextStoreQueueProbeMessage>([state] { ++state->queued; }));
			session = E_FAIL;
			require(store->RequestLock(TS_LF_READWRITE, &session) == S_OK && session == TS_S_ASYNC &&
				state->grants == 0 && _textStoreDrainScheduled && _textStoreQueueTimer.IsEnabled(),
				"The read-only tentative fixture did not acknowledge and arm a genuinely deferred raw write lock.");
			return 1;
		}
		require(mode == 5, "Unknown post-review TSF fixture selector.");
		LONG start = 7, end = 7, next = 7;
		ULONG fetched = 7, plain = 7, runs = 7;
		TsViewCookie view = 7;
		TS_SELECTION_ACP selection{};
		TS_TEXTCHANGE change{7, 7, 7};
		RECT rectangle{1, 2, 3, 4};
		BOOL clipped = TRUE;
		require(store->QueryInsert(0, 0, 0, &start, &end) == TS_E_NOLOCK && !start && !end,
			"QueryInsert retained outputs after rejecting an unlocked caller.");
		start = 7;
		require(store->QueryInsert(0, 0, 0, &start, nullptr) == E_INVALIDARG && !start,
			"QueryInsert changed argument/lock precedence or failed to clear its valid output.");
		selection.acpStart = 7;
		require(store->GetSelection(0, 1, &selection, &fetched) == TS_E_NOLOCK && !fetched && !selection.acpStart,
			"GetSelection retained advertised results without a document lock.");
		require(store->GetText(0, 0, nullptr, 0, &plain, nullptr, 0, &runs, &next) == TS_E_NOLOCK && !plain && !runs && !next,
			"GetText retained advertised results without a document lock.");
		require(store->GetEndACP(&start) == TS_E_NOLOCK && !start && store->GetActiveView(&view) == TS_E_NOLOCK && !view &&
			store->GetActiveView(nullptr) == TS_E_NOLOCK,
			"Read-query defaults changed the original lock-versus-pointer precedence.");
		require(store->GetTextExt(0, 0, 0, &rectangle, &clipped) == TS_E_NOLOCK && !rectangle.left && !rectangle.bottom && !clipped,
			"GetTextExt retained geometry after rejecting an unlocked caller.");
		rectangle = {1, 2, 3, 4};
		require(store->GetScreenExt(1, &rectangle) == E_INVALIDARG && !rectangle.left && !rectangle.bottom,
			"GetScreenExt changed view/lock precedence or retained failed geometry.");
		require(store->SetText(0, 0, 0, L"x", 1, &change) == TS_E_NOLOCK && !change.acpStart && !change.acpOldEnd && !change.acpNewEnd,
			"An unlocked SetText retained change metadata.");
		IDataObject *data = reinterpret_cast<IDataObject *>(uintptr_t{1});
		IUnknown *object = reinterpret_cast<IUnknown *>(uintptr_t{1});
		require(store->GetFormattedText(0, 0, &data) == E_NOTIMPL && !data &&
			store->GetEmbedded(0, GUID_NULL, IID_IUnknown, &object) == E_NOTIMPL && !object,
			"An unsupported COM output retained an unowned interface pointer.");
		{
			TextStoreLockSession write(*this, READWRITE);
			const bool wasReadonly = pdoc->IsReadOnly();
			struct RestoreReadonly { Document &document; bool value; ~RestoreReadonly() { document.SetReadOnly(value); } } restore{*pdoc, wasReadonly};
			pdoc->SetReadOnly(false);
			WndProc(Message::SetCodePage, CpUtf8, 0);
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("abc"));
			change = {7, 7, 7};
			require(store->SetText(0, 1, 2, nullptr, 0, &change) == S_OK && AutomationText(0, pdoc->Length()) == L"ac" &&
				change.acpStart == 1 && change.acpOldEnd == 2 && change.acpNewEnd == 1,
				"A null zero-length SetText did not perform a real deletion.");
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("abc"));
			WndProc(Message::SetSel, 1, 2);
			require(store->InsertTextAtSelection(0, nullptr, 0, &start, &end, &change) == S_OK && AutomationText(0, pdoc->Length()) == L"ac",
				"A null zero-length insertion did not delete its selection.");
			change = {7, 7, 7};
			require(store->SetText(0, 0, 0, nullptr, 1, &change) == E_POINTER && !change.acpStart &&
				store->SetText(0, 999, 999, L"x", 1, &change) == TS_E_INVALIDPOS && !change.acpNewEnd,
				"SetText changed nonempty-null validation or retained invalid-range metadata.");
			pdoc->SetReadOnly(true);
			change = {7, 7, 7};
			require(store->SetText(0, 0, 0, L"x", 1, &change) == TS_E_READONLY && !change.acpStart && !change.acpOldEnd && !change.acpNewEnd,
				"A read-only SetText retained change metadata.");
			pdoc->SetReadOnly(false);
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("abc"));
			{
				struct RestoreFault { uint8_t &fault; ~RestoreFault() { fault = 0; } } fault{_textStoreFault};
				_textStoreFault = 2;
				change = {7, 7, 7};
				require(store->SetText(0, 1, 1, L"x", 1, &change) == E_ABORT && !change.acpStart && !change.acpOldEnd && !change.acpNewEnd &&
					AutomationText(0, pdoc->Length()) == L"abc", "A pre-edit SetText exception advertised stale change metadata.");
				_textStoreFault = 5;
				change = {7, 7, 7};
				require(store->SetText(0, 1, 1, L"x", 1, &change) == E_FAIL && !change.acpStart && !change.acpOldEnd && !change.acpNewEnd &&
					AutomationText(0, pdoc->Length()) == L"axbc", "A failed SetText publication advertised metadata or rolled back its committed text.");
			}
			WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("aa\rbb"));
			WndProc(Message::SetSelection, 3, 3);
			const bool wasMultiple = multipleSelection, wasAdditional = additionalSelectionTyping;
			struct RestoreMultiple { bool &multiple, &additional; bool oldMultiple, oldAdditional; ~RestoreMultiple() { multiple = oldMultiple; additional = oldAdditional; } } multi{multipleSelection, additionalSelectionTyping, wasMultiple, wasAdditional};
			multipleSelection = additionalSelectionTyping = true;
			WndProc(Message::AddSelection, 0, 0);
			WndProc(Message::SetMainSelection, 0, 0);
			require(store->SetText(0, 3, 3, L"X", 1, &change) == S_OK && _multiCorrect != 0,
				"The selection-echo fixture failed to make an actual multi-caret correction.");
			const LONG unadjusted = static_cast<LONG>(_multiInsert), adjusted = static_cast<LONG>(_multiInsert + _multiCorrect);
			selection = {unadjusted, unadjusted, {TS_AE_END, FALSE}};
			require(store->SetSelection(1, &selection) == S_OK && DocPositionToAcp(sel.MainCaret()) == adjusted && !_multiInsert && !_multiCorrect &&
				store->SetSelection(1, &selection) == S_OK && DocPositionToAcp(sel.MainCaret()) == unadjusted,
				"A second raw SetSelection incorrectly reused the first multi-caret echo correction.");
		}
		return 1;
	}

	sptr_t ScintillaWinUI::ProbeTextStoreGeometry()
	{
		const auto require = [](bool valid, const char *message) { if (!valid) throw std::runtime_error(message); };
		if (_idleFinalized || _lock != NONE || !_mainWrapper->IsDrawingVisible()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		const auto store = get_strong().as<ITextStoreACP2>();
		const auto revision = _documentRevision;
		const auto ranges = sel.RangesCopy();
		TextStoreLockSession lock(*this, READONLY);
		require(static_cast<bool>(lock), "The geometry output probe needs its actual read lock.");
		LONG end = 0;
		require(store->GetEndACP(&end) == S_OK && end > 10, "The painted geometry fixture must contain its real offscreen suffix.");
		RECT rectangle{1, 2, 3, 4}; BOOL clipped = TRUE;
		require(store->GetTextExt(0, 0, 1, &rectangle, &clipped) == S_OK && !clipped &&
			rectangle.right > rectangle.left && rectangle.bottom > rectangle.top, "Visible raw text geometry must first return a real unclipped rectangle.");
		WinUIEditor::Wrapper::WindowBounds origin;
		require(QueryTextExtent(0, 0, 1, &rectangle, &clipped, origin) == S_OK && origin &&
			QueryScreenExtent(0, &rectangle, origin) == S_OK, "Paired layout extents need one screen origin.");
		origin.reset();
		require(QueryTextExtent(0, end - 1, end, &rectangle, &clipped, origin) == TS_E_NOLAYOUT && !origin &&
			QueryScreenExtent(0, &rectangle, origin) == S_OK && origin, "Control geometry must still work for offscreen text.");
		rectangle = {1, 2, 3, 4}; clipped = FALSE;
		require(store->GetTextExt(0, 0, end, &rectangle, &clipped) == S_OK && clipped &&
			rectangle.right > rectangle.left && rectangle.bottom > rectangle.top, "A visible prefix with an offscreen suffix must preserve successful clipped output.");
		const auto neutral = [&]() { return !rectangle.left && !rectangle.top && !rectangle.right && !rectangle.bottom && !clipped; };
		rectangle = {1, 2, 3, 4}; clipped = TRUE;
		require(store->GetTextExt(0, end - 1, end, &rectangle, &clipped) == TS_E_NOLAYOUT && neutral(),
			"An actual offscreen text range leaked clipped or rectangle output on TS_E_NOLAYOUT.");
		{
			const auto margin = WndProc(Message::GetMarginLeft, 0, 0);
			struct RestoreMargin { ScintillaWinUI &view; sptr_t margin; ~RestoreMargin() noexcept {
				try { view.WndProc(Message::SetMarginLeft, 0, margin); } catch (...) {}
			} } restore{*this, margin};
			WndProc(Message::SetMarginLeft, 0, static_cast<sptr_t>(_mainWrapper->Width()) + 64);
			require(GetTextRectangle().Empty(), "The real margin setter must consume the geometry fixture's text viewport.");
			rectangle = {1, 2, 3, 4}; clipped = TRUE;
			require(store->GetTextExt(0, 0, 1, &rectangle, &clipped) == TS_E_NOLAYOUT && neutral(),
				"An actual empty text viewport leaked clipped or rectangle output on TS_E_NOLAYOUT.");
		}
		{
			struct RestoreFault { uint8_t &current; uint8_t previous; ~RestoreFault() { current = previous; } } restore{_textStoreFault, _textStoreFault};
			for (const auto failure : {uint8_t{16}, uint8_t{17}}) {
				_textStoreFault = failure;
				rectangle = {1, 2, 3, 4}; clipped = TRUE;
				require(store->GetTextExt(0, 0, end, &rectangle, &clipped) == (failure == 16 ? E_OUTOFMEMORY : E_ABORT) && neutral(),
					"A raw text geometry failure escaped the COM fence or published partial geometry output.");
			}
		}
		lock.Finish();
		require(_lock == NONE && _documentRevision == revision && sel.RangesCopy() == ranges,
			"Raw geometry output checks retained a lock or changed document/selection state.");
		return 1;
	}

	sptr_t ScintillaWinUI::ProbeNativeAdmissions()
	{
		const auto require = [](bool valid, const char *message) { if (!valid) throw std::runtime_error(message); };
		if (_idleFinalized || _lock != NONE || _readLeases || !notifyq.empty() || !msgq.empty()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		WndProc(Message::SetCodePage, CpUtf8, 0);
		WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("{\"ok\":true}"));
		const auto installExternal = [&]() {
			auto state = std::make_shared<WinUIEditor::SyntaxHighlightingState>();
			state->Reset(*pdoc);
			auto lexer = WinUIEditor::CreateSyntaxLexer("json", state);
			WndProc(Message::SetILexer, 0, reinterpret_cast<sptr_t>(lexer.get()));
			(void)lexer.release();
		};
		SetSyntaxLexer(L"", {}, {}, {});
		require(!pdoc->HasStyleStorage(), "The external lexer regression starts with actual optional StylesNone storage.");
		installExternal();
		require(pdoc->HasStyleStorage() && !pdoc->StyleStorageIsOptional() && !_syntaxState && !_syntaxMemoryPaused,
			"An external lexer must restore mandatory storage and retire managed syntax ownership.");
		pdoc->StartStyling(0); pdoc->SetStyleFor(pdoc->Length(), 7);
		require(pdoc->StyleAt(0) == 7, "Mandatory storage must accept real token bytes after external lexer adoption.");
		SetSyntaxLexer(L"json", {}, {}, {});
		installExternal();
		const auto externalIdentifier = WndProc(Message::GetLexer, 0, 0);
		const std::string longLine(65537, 'x');
		WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>(longLine.c_str()));
		require(!_syntaxState && !_syntaxMemoryPaused && pdoc->HasStyleStorage() && !pdoc->StyleStorageIsOptional() &&
			WndProc(Message::GetLexer, 0, 0) == externalIdentifier,
			"A retired managed syntax controller disabled or replaced its successor's mandatory external lexer storage.");
		WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("{\"ok\":true}"));
		{
			AcquireReadLease();
			struct Release { ScintillaWinUI &view; ~Release() { view.ReleaseReadLease(); } } lease{*this};
			installExternal();
			SetSyntaxLexer(L"json", {}, {}, {});
			require(pdoc->IsReadOnly() && _syntaxState, "Ordinary byte readers must still permit UI-thread lexer/color changes.");
		}
		{
			AcquireReadLease();
			const auto policy = AcquireLexerChangeLease();
			struct Release { ScintillaWinUI &view; ~Release() { view.ReleaseLexerChangeLease(); view.ReleaseReadLease(); } } lease{*this};
			for (const bool raw : {false, true}) {
				bool rejected = false;
				try { if (raw) WndProc(Message::SetILexer, 0, 0); else SetSyntaxLexer(L"", {}, {}, {}); }
				catch (winrt::hresult_error const &error) { rejected = error.code() == E_ILLEGAL_METHOD_CALL; }
				require(rejected, "Both lexer entry points must reject the same actual regex-style lease.");
			}
		}
		// Exercise the actual queue ownership transfer, with the same length0
		// text contract emitted by Scintilla's completion producers.
		using Callback = decltype(_wndProc);
		struct Restore { Callback &current; Callback previous; ~Restore() { current = std::move(previous); } } restore{_wndProc, _wndProc};
		std::vector<std::string> delivered;
		bool collecting = false, rejectedDuringModify = false;
		_wndProc = [&](auto const &, UINT message, WPARAM, LPARAM data) -> LRESULT {
			if (message == WM_NOTIFY) {
				const auto notification = reinterpret_cast<const NotificationData *>(data);
				if (!collecting && notification->nmhdr.code == Notification::Modified &&
					FlagSet(notification->modificationType, ModificationFlags::BeforeInsert)) {
					try { WndProc(Message::SetILexer, 0, 0); }
					catch (winrt::hresult_error const &error) { rejectedDuringModify = error.code() == E_ILLEGAL_METHOD_CALL; }
				}
				if (collecting && notification->text)
					delivered.emplace_back(notification->text, notification->nmhdr.code == Notification::Modified ?
						static_cast<size_t>(notification->length) : std::strlen(notification->text));
			}
			return 0;
		};
		WndProc(Message::InsertText, 0, reinterpret_cast<sptr_t>("x"));
		require(rejectedDuringModify, "A real before-insert observer must not replace the active lexer during document modification.");
		collecting = true;
		TextStoreLockSession lock(*this, READWRITE);
		require(static_cast<bool>(lock), "The notification payload fixture needs its actual text-store lock.");
		for (const auto code : {Notification::AutoCSelection, Notification::UserListSelection, Notification::AutoCSelectionChange,
			Notification::AutoCCompleted, Notification::URIDropped}) {
			std::string value = "completion-\xc3\xa9";
			NotificationData notification{}; notification.nmhdr.code = code; notification.text = value.c_str();
			NotifyParent(notification);
			value.assign(value.size(), 'x');
		}
		{
			std::string value{"a\0b", 3};
			NotificationData notification{}; notification.nmhdr.code = Notification::Modified;
			notification.text = value.data(); notification.length = 3;
			NotifyParent(notification);
			value.assign(3, 'x');
		}
		require(delivered.empty() && notifyq.size() == 6, "Payload notifications must really wait under the lock.");
		lock.Finish();
		require(delivered.size() == 6 && std::all_of(delivered.begin(), delivered.begin() + 5, [](const auto &value) { return value == "completion-\xc3\xa9"; }) &&
			delivered.back() == std::string("a\0b", 3),
			"Queued NUL-terminated completion/URI payloads were truncated or borrowed after their producers retired.");
		return 1;
	}

	winrt::Windows::Foundation::IAsyncAction ScintillaWinUI::ProbeDragAsync(sptr_t mode)
	{
		using namespace winrt::Windows::ApplicationModel::DataTransfer;
		using Operation = DataPackageOperation;
		using Modifiers = winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers;
		auto lifetime = get_strong();
		if (mode == 30 || mode == 31) {
			// An external source asks to move a character two columns past EOL.
			DataPackage external;
			external.SetText(L"b");
			const auto point = LocationFromPosition(SelectionPosition(pdoc->Length(), 2));
			const winrt::Windows::Foundation::Point target{ static_cast<float>(point.x), static_cast<float>(point.y + vs.lineHeight / 2.0) };
			const auto result = co_await DropAsync(target, external.GetView(), Operation::Move, Modifiers::None);
			if (result != (mode == 30 ? Operation::None : Operation::Move)) winrt::throw_hresult(E_FAIL);
			co_return;
		}
		if (sel.Empty() || _dragSource || inDragDrop != DragDrop::none || !CanMutateForDrag())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		CaptureDragSource();
		const auto source = _dragSource;
		struct ResetDrag {
			ScintillaWinUI &editor;
			~ResetDrag() {
				editor.inDragDrop = DragDrop::none;
				editor._dragSource.reset();
			}
		} reset{ *this };
		DataPackage package;
		package.SetText(GetDragData());
		if (mode == 26) {
			// An external target can acknowledge Move after reading only public text.
			const auto text = co_await package.GetView().GetTextAsync();
			if (source->hasNul && text != L"A \u03A9\U0001F600") winrt::throw_hresult(E_FAIL);
			CompleteExternalMove(*source);
			co_return;
		}
		if (mode == 27) {
			// Change just the middle island through the real range messages.
			const auto corners = sel.ToString();
			WndProc(Message::SetSelectionNAnchor, 1, 7);
			WndProc(Message::SetSelectionNCaret, 1, 8);
			if (corners != sel.ToString() || DragSourceCurrent(*source)) winrt::throw_hresult(E_FAIL);
			CompleteExternalMove(*source);
		}
		const auto position = mode == 28 ? pdoc->LineEnd(1) :
			mode == 29 ? sel.RangeMain().Start().Position() + 1 : pdoc->LineStart(pdoc->LinesTotal() - 1);
		const auto point = LocationFromPosition(position);
		const winrt::Windows::Foundation::Point target{ static_cast<float>(point.x), static_cast<float>(point.y + vs.lineHeight / 2.0) };
		const auto result = co_await DropAsync(target, package.GetView(),
			Operation::Move | Operation::Copy, mode == 25 ? Modifiers::Control : Modifiers::None);
		const auto expected = mode == 27 || mode == 29 ? Operation::None :
			mode == 25 ? Operation::Copy : Operation::Move;
		if (result != expected) winrt::throw_hresult(E_FAIL);
	}

	winrt::Windows::Foundation::IAsyncAction ScintillaWinUI::ProbePasteContentAsync(sptr_t mode)
	{
		using namespace winrt::Windows::ApplicationModel::DataTransfer;
		auto lifetime = get_strong();
		const auto control = _wndProcTag.get().as<winrt::DUXC::Control>();
		if (_idleFinalized || _lock != NONE || _readLeases || !control.IsEnabled() || pdoc->IsReadOnly())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("abc"));
		WndProc(Message::SetSel, 1, 2);
		struct State
		{
			bool provider{}, lease{}, readOnly{};
			std::atomic<HRESULT> failure{S_OK};
			std::unique_ptr<TextStoreLockSession> session;
			std::wstring expected;
			std::vector<SelectionRange> ranges;
			size_t main{};
			uint64_t revision{};
		};
		auto state = std::make_shared<State>();
		auto snapshot = [this, state]() {
			state->expected = AutomationText(0, pdoc->Length());
			state->ranges = sel.RangesCopy();
			state->main = sel.Main();
			state->revision = _documentRevision;
		};
		snapshot();
		struct Cleanup
		{
			ScintillaWinUI &view;
			winrt::DUXC::Control control;
			std::shared_ptr<State> state;
			~Cleanup() noexcept
			{
				state->session.reset();
				if (state->lease) view.ReleaseReadLease();
				if (state->readOnly) view.pdoc->SetReadOnly(false);
				try { if (!view._idleFinalized) control.IsEnabled(true); } catch (...) {}
			}
		} cleanup{*this, control, state};
		DataPackage package;
		if (mode == 0)
			package.SetWebLink(winrt::Windows::Foundation::Uri(L"https://example.invalid/"));
		else
		{
			// The provider may be called from another apartment. Hold its actual
			// deferral and perform every fixture mutation on the captured owner.
			const auto render = [](winrt::apartment_context owner, winrt::weak_ref<ScintillaWinUI> weak, std::weak_ptr<State> weakState,
				sptr_t scenario, DataProviderRequest request, DataProviderDeferral deferral) -> winrt::fire_and_forget {
				const auto held = weakState.lock();
				try
				{
					co_await owner;
					const auto self = weak.get();
					if (!self || !held) winrt::throw_hresult(RO_E_CLOSED);
					held->provider = true;
					if (scenario == 2) self->_wndProcTag.get().as<winrt::DUXC::Control>().IsEnabled(false);
					if (scenario == 3) { self->AcquireReadLease(); held->lease = true; }
					if (scenario == 4) {
						held->session = std::make_unique<TextStoreLockSession>(*self, READWRITE);
						if (!*held->session) winrt::throw_hresult(E_FAIL);
						const auto peer = winrt::WinUIEditor::EditorBaseControlAutomationPeer(
							self->_wndProcTag.get().as<winrt::WinUIEditor::EditorBaseControl>());
						const auto value = peer.as<winrt::DUX::Automation::Provider::IValueProvider>();
						bool rejected = false;
						try { value.SetValue(L"locked automation paste"); }
						catch (winrt::hresult_error const &error) { rejected = error.code() == static_cast<HRESULT>(UIA_E_INVALIDOPERATION); }
						if (!rejected || self->sel.MainCaret() != 2 || self->sel.MainAnchor() != 1 || self->AutomationText(0, self->pdoc->Length()) != L"abc")
							winrt::throw_hresult(E_FAIL);
					}
					if (scenario == 5) self->WndProc(Message::SetSel, 0, 0);
					if (scenario == 6) self->WndProc(Message::InsertText, 0, reinterpret_cast<sptr_t>("z"));
					if (scenario == 7) { self->pdoc->SetReadOnly(true); held->readOnly = true; }
					held->expected = self->AutomationText(0, self->pdoc->Length());
					held->ranges = self->sel.RangesCopy();
					held->main = self->sel.Main();
					held->revision = self->_documentRevision;
				}
				catch (...) { if (held) held->failure = winrt::to_hresult(); }
				try { request.SetData(winrt::box_value(winrt::hstring{L"X"})); }
				catch (...) { if (held) held->failure = winrt::to_hresult(); }
				try { deferral.Complete(); }
				catch (...) { if (held) held->failure = winrt::to_hresult(); }
			};
			package.SetDataProvider(StandardDataFormats::Text(), [owner = winrt::apartment_context{}, weak = get_weak(), weakState = std::weak_ptr<State>{state}, mode, render](DataProviderRequest const &request) {
				render(owner, weak, weakState, mode, request, request.GetDeferral());
			});
		}
		co_await PasteContentAsync(package.GetView());
		bool valid = state->failure == S_OK && (mode == 0 ? !state->provider : state->provider);
		if (mode == 1)
			valid = valid && AutomationText(0, pdoc->Length()) == L"aXc" && sel.MainCaret() == 2 && sel.MainAnchor() == 2 && _documentRevision > state->revision;
		else
		{
			valid = valid && AutomationText(0, pdoc->Length()) == state->expected && _documentRevision == state->revision &&
				sel.Main() == state->main && sel.Count() == state->ranges.size();
			for (size_t index = 0; valid && index < state->ranges.size(); ++index)
				valid = sel.Range(index) == state->ranges[index];
		}
		if (!valid) throw std::runtime_error("Actual fake DataPackage paste contract: mode=" + std::to_string(mode) +
			" provider=" + std::to_string(state->provider) + " providerHR=" + std::to_string(state->failure.load()) +
			" textMatches=" + std::to_string(AutomationText(0, pdoc->Length()) == state->expected) +
			" revision=" + std::to_string(_documentRevision) + "/" + std::to_string(state->revision) +
			" caret=" + std::to_string(sel.MainCaret()) + " anchor=" + std::to_string(sel.MainAnchor()) +
			" lock=" + std::to_string(_lock) + " readOnly=" + std::to_string(pdoc->IsReadOnly()) +
			" enabled=" + std::to_string(control.IsEnabled()));
	}

	sptr_t ScintillaWinUI::ProbeRetiredTextServices(sptr_t mode)
	{
		using namespace TextStoreProbe;
		using namespace winrt::Windows::Foundation;
		if (_idleFinalized || _lock != NONE || !msgq.empty() || !notifyq.empty() ||
			_textStoreDrainScheduled || _deferredLock != NONE || mode < 0 || mode > 1)
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		const auto require = [](bool condition, const char *message) {
			if (!condition) throw std::runtime_error(message);
		};
		const auto owner = _wndProcTag.get().as<winrt::WinUIEditor::IEditorAccess>();
		require(static_cast<bool>(owner), "The retirement probe needs its actual native control owner.");
		const auto self = get_strong();
		const auto store = self.as<ITextStoreACP2>();
		const auto composition = self.as<ITfContextOwnerCompositionSink>();
		auto sink = winrt::make_self<TextStoreProbeSink>();
		struct Restore
		{
			ScintillaWinUI &view;
			winrt::com_ptr<TextStoreProbeSink> probe;
			winrt::com_ptr<ITextStoreACPSink> sink;
			winrt::com_ptr<IUnknown> identity;
			DWORD mask;
			bool core;
			CoreTextEditContext context;
			~Restore() noexcept
			{
				probe->granted = {};
				if (!view._idleFinalized)
				{
					view._tfTextStoreACPSink = std::move(sink);
					view._sinkUnk = std::move(identity);
					view._textStoreSinkMask = mask;
					++view._textStoreSinkGeneration;
					view._tsfCore = core;
					view._editContext = context;
				}
			}
		} restore{*this, sink, _tfTextStoreACPSink, _sinkUnk, _textStoreSinkMask, _tsfCore, _editContext};
		_tfTextStoreACPSink = sink.as<ITextStoreACPSink>();
		_sinkUnk = sink.as<IUnknown>();
		_textStoreSinkMask = TS_AS_ALL_SINKS;
		++_textStoreSinkGeneration;
		_tsfCore = false;
		if (mode == 1)
		{
			const std::array<winrt::hstring, 1> keywords{L"false null true"};
			SetSyntaxLexer(L"json", keywords, {}, {});
		}
		WndProc(Message::SetText, 0, reinterpret_cast<sptr_t>("abc"));
		WndProc(Message::SetSel, 1, 1);
		struct State { std::string bytes, selection; uint64_t documentVersion, selectionVersion; };
		const auto snapshot = [&] {
			std::string bytes(static_cast<size_t>(pdoc->Length()), '\0');
			pdoc->GetCharRange(bytes.data(), 0, pdoc->Length());
			return State{std::move(bytes), sel.ToString(), _documentRevision, selectionRevision};
		};
		const auto unchanged = [&](const State &before) {
			const auto after = snapshot();
			return after.bytes == before.bytes && after.selection == before.selection &&
				after.documentVersion == before.documentVersion && after.selectionVersion == before.selectionVersion;
		};
		const auto retire = [&] {
			require(owner.SendMessage(winrt::WinUIEditor::ScintillaMessage::PrivateLexerCall, 0x4e50000b, 0) == 1 && _idleFinalized,
				"The text-service probe did not finalize its real control through the owning lifecycle.");
		};
		const auto rejectComposition = [&] {
			BOOL accepted = TRUE;
			require(composition->OnStartComposition(nullptr, &accepted) == RO_E_CLOSED && !accepted && !IsComposing() &&
				composition->OnUpdateComposition(nullptr, nullptr) == RO_E_CLOSED && composition->OnEndComposition(nullptr) == S_OK && !IsComposing(),
				"Retired composition callbacks revived composition state or rejected legitimate end cleanup.");
		};
		if (mode == 0)
		{
			// Retain actual event delegates before source revocation, then deliver
			// them with the existing CoreText ABI argument adapters after retirement.
			const TypedEventHandler<CoreTextEditContext, CoreTextTextUpdatingEventArgs> update{this, &ScintillaWinUI::OnTextUpdating};
			const TypedEventHandler<CoreTextEditContext, CoreTextSelectionUpdatingEventArgs> select{this, &ScintillaWinUI::OnSelectionUpdating};
			const TypedEventHandler<CoreTextEditContext, CoreTextCompositionStartedEventArgs> start{this, &ScintillaWinUI::OnCompositionStarted};
			const TypedEventHandler<CoreTextEditContext, CoreTextCompositionCompletedEventArgs> end{this, &ScintillaWinUI::OnCompositionCompleted};
			const TypedEventHandler<CoreTextEditContext, IInspectable> focus{this, &ScintillaWinUI::OnFocusRemoved};
			const TypedEventHandler<CoreTextServicesManager, IInspectable> language{this, &ScintillaWinUI::OnInputLanguageChanged};
			auto context = winrt::make_self<EditContext>();
			auto text = winrt::make_self<TextUpdate>();
			auto selection = winrt::make_self<SelectionUpdate>();
			const auto projected = context.as<CoreTextEditContext>();
			_editContext = projected;
			_tsfCore = true;
			text->range = {1, 2}; text->selection = {2, 2}; text->text = L"X";
			update(projected, text.as<CoreTextTextUpdatingEventArgs>());
			selection->selection = {0, 1};
			select(projected, selection.as<CoreTextSelectionUpdatingEventArgs>());
			start(projected, nullptr);
			require(text->result == CoreTextTextUpdatingResult::Succeeded && selection->result == CoreTextSelectionUpdatingResult::Succeeded &&
				snapshot().bytes == "aXc" && sel.MainCaret() == 1 && sel.MainAnchor() == 0 && IsComposing(),
				"The captured CoreText delegates must first accept a real live edit, selection and composition.");
			end(projected, nullptr);
			require(!IsComposing(), "The live captured composition must complete before retirement.");
			const auto before = snapshot();
			retire();
			const auto focused = hasFocus;
			text->range = {0, 0}; text->selection = {4, 4}; text->text = L"late";
			text->result = CoreTextTextUpdatingResult::Succeeded;
			selection->selection = {0, 0}; selection->result = CoreTextSelectionUpdatingResult::Succeeded;
			update(projected, text.as<CoreTextTextUpdatingEventArgs>());
			select(projected, selection.as<CoreTextSelectionUpdatingEventArgs>());
			start(projected, nullptr);
			language(nullptr, nullptr);
			focus(projected, nullptr);
			end(projected, nullptr);
			require(text->result == CoreTextTextUpdatingResult::Failed && selection->result == CoreTextSelectionUpdatingResult::Failed &&
				unchanged(before) && hasFocus == focused && !IsComposing(),
				"Captured late CoreText delegates changed text/selection/revisions or admitted a retired update.");
			TextStoreLockSession rejected(*this, READWRITE);
			require(!rejected && _lock == NONE, "Retirement still admitted a fresh CoreText text-store lock.");
			rejectComposition();
		}
		else
		{
			int grants = 0;
			sink->granted = [&](DWORD access) -> HRESULT
			{
				++grants;
				TS_TEXTCHANGE change{};
				TS_SELECTION_ACP selection{1, 2, {TS_AE_END, FALSE}};
				LONG begin = 0, finish = 0;
				require(access == TS_LF_READWRITE && store->SetText(0, 1, 2, L"X", 1, &change) == S_OK &&
					store->SetSelection(1, &selection) == S_OK && store->InsertTextAtSelection(0, L"Y", 1, &begin, &finish, &change) == S_OK &&
					begin == 1 && finish == 2 && snapshot().bytes == "aYc" && sel.MainCaret() == 2 && sel.MainAnchor() == 2,
					"The raw ABI fixture must first accept real live SetText/SetSelection/InsertTextAtSelection requests.");
				TS_STATUS status{};
				TS_SELECTION_ACP queried{};
				ULONG fetched = 0, plainCount = 0, runCount = 0;
				LONG next = 0, endAcp = 0;
				TsViewCookie activeView = 1;
				std::array<WCHAR, 8> text{};
				TS_RUNINFO run{};
				require(store->GetStatus(&status) == S_OK && store->QueryInsert(0, 1, 1, &begin, &finish) == S_OK && begin == 0 && finish == 1 &&
					store->GetSelection(TF_DEFAULT_SELECTION, 1, &queried, &fetched) == S_OK && fetched == 1 && queried.acpStart == 2 && queried.acpEnd == 2 &&
					store->GetText(0, -1, text.data(), static_cast<ULONG>(text.size()), &plainCount, &run, 1, &runCount, &next) == S_OK &&
					std::wstring_view(text.data(), plainCount) == L"aYc" && next == 3 &&
					store->GetEndACP(&endAcp) == S_OK && endAcp == 3 && store->GetActiveView(&activeView) == S_OK && activeView == 0,
					"The six raw read/query methods must expose live document, selection and view state before retirement.");
				{
					struct RestoreFault { uint8_t &current; uint8_t previous; ~RestoreFault() { current = previous; } } fault{_textStoreFault, _textStoreFault};
					for (const auto failure : {uint8_t{14}, uint8_t{15}})
					{
						_textStoreFault = failure;
						plainCount = runCount = 7; next = 7;
						require(store->GetText(0, -1, text.data(), static_cast<ULONG>(text.size()), &plainCount, &run, 1, &runCount, &next) ==
							(failure == 14 ? E_OUTOFMEMORY : E_ABORT) && !plainCount && !runCount && !next,
							"A real raw GetText failure escaped its COM boundary or retained published output counts.");
					}
				}
				BOOL accepted = FALSE;
				require(composition->OnStartComposition(nullptr, &accepted) == S_OK && accepted && IsComposing() &&
					composition->OnEndComposition(nullptr) == S_OK && !IsComposing(), "The raw live composition start/end fixture failed.");
				RECT rectangle{};
				BOOL clipped = FALSE;
				require(store->GetTextExt(0, 0, 1, &rectangle, &clipped) == S_OK && rectangle.right > rectangle.left && rectangle.bottom > rectangle.top &&
					store->GetScreenExt(0, &rectangle) == S_OK && rectangle.right > rectangle.left && rectangle.bottom > rectangle.top,
					"The raw geometry fixture must first expose real live text and screen layout.");
				{
					const auto control = _wndProcTag.get().as<winrt::DUXC::Control>();
					struct RestoreVisibility
					{
						winrt::DUXC::Control control;
						winrt::DUX::Visibility previous;
						~RestoreVisibility() noexcept { try { control.Visibility(previous); } catch (...) {} }
					} visibility{control, control.Visibility()};
					control.Visibility(winrt::DUX::Visibility::Collapsed);
					const auto layout = LayoutActivityState();
					const auto queued = notifyq.size();
					rectangle = {1, 2, 3, 4}; clipped = TRUE;
					require(store->GetTextExt(0, 0, 1, &rectangle, &clipped) == TS_E_NOLAYOUT && !clipped &&
						!rectangle.left && !rectangle.top && !rectangle.right && !rectangle.bottom,
						"A hidden raw text-range request must return cleared no-layout output before styling or measurement.");
					rectangle = {1, 2, 3, 4};
					require(store->GetScreenExt(0, &rectangle) == TS_E_NOLAYOUT && !rectangle.left && !rectangle.top && !rectangle.right && !rectangle.bottom &&
						layout == LayoutActivityState() && queued == notifyq.size(), "Hidden raw geometry reallocated layout or queued a notification.");
				}
				// Leave real lexer work pending so a retired geometry request would
				// otherwise enter styling and its synchronous notification path.
				pdoc->ModifiedAt(0);
				const auto before = snapshot();
				retire();
				require(_lock == READWRITE, "Retirement must leave the granted session owned until it unwinds.");
				status = {1, 1}; queried = {1, 2, {TS_AE_END, TRUE}}; fetched = plainCount = runCount = 7;
				begin = finish = next = endAcp = 7; activeView = 7;
				require(store->GetStatus(&status) == RO_E_CLOSED && !status.dwDynamicFlags && !status.dwStaticFlags &&
					store->QueryInsert(0, 1, 1, &begin, &finish) == RO_E_CLOSED && !begin && !finish &&
					store->GetSelection(TF_DEFAULT_SELECTION, 1, &queried, &fetched) == RO_E_CLOSED && !fetched && !queried.acpStart && !queried.acpEnd &&
					store->GetText(0, -1, text.data(), static_cast<ULONG>(text.size()), &plainCount, &run, 1, &runCount, &next) == RO_E_CLOSED && !plainCount && !runCount && !next &&
					store->GetEndACP(&endAcp) == RO_E_CLOSED && !endAcp && store->GetActiveView(&activeView) == RO_E_CLOSED && !activeView,
					"A retained raw read/query method accessed retired document state or retained nonzero output.");
				const auto retiredLayout = LayoutActivityState();
				const auto retiredStyleClock = pdoc->GetStyleClock();
				rectangle = {1, 2, 3, 4}; clipped = TRUE;
				require(store->GetTextExt(0, 0, 1, &rectangle, &clipped) == RO_E_CLOSED && !clipped &&
					!rectangle.left && !rectangle.top && !rectangle.right && !rectangle.bottom,
					"A retired raw text-range request must fail closed with cleared output.");
				rectangle = {1, 2, 3, 4};
				require(store->GetScreenExt(0, &rectangle) == RO_E_CLOSED && !rectangle.left && !rectangle.top && !rectangle.right && !rectangle.bottom,
					"A retired raw screen request must fail closed with cleared output.");
				NotificationData late{};
				late.nmhdr.code = Notification::UpdateUI;
				NotifyParent(late);
				require(retiredLayout == LayoutActivityState() && retiredStyleClock == pdoc->GetStyleClock() && notifyq.empty() && unchanged(before),
					"Retired raw geometry or notification delivery recreated layout, styles, document state or pending queues.");
				selection.acpStart = selection.acpEnd = 0;
				require(store->SetText(0, 0, 0, L"late", 4, &change) == RO_E_CLOSED && store->SetSelection(1, &selection) == RO_E_CLOSED &&
					store->InsertTextAtSelection(0, L"late", 4, &begin, &finish, &change) == RO_E_CLOSED && unchanged(before),
					"A retained raw READWRITE grant mutated bytes/selection/revisions after reentrant owner finalization.");
				PasteText(L"late paste");
				require(unchanged(before), "A retained direct native paste revived terminal document or selection state.");
				rejectComposition();
				return S_OK;
			};
			HRESULT granted = E_FAIL;
			require(store->RequestLock(TS_LF_READWRITE | TS_LF_SYNC, &granted) == S_OK && granted == S_OK && grants == 1,
				"The real raw granted session did not unwind successfully exactly once after reentrant finalization.");
		}
		TS_STATUS retiredStatus{1, 1};
		require(store->GetStatus(&retiredStatus) == RO_E_CLOSED && !retiredStatus.dwDynamicFlags && !retiredStatus.dwStaticFlags &&
			store->GetStatus(nullptr) == E_INVALIDARG && store->GetEndACP(nullptr) == E_POINTER && store->GetActiveView(nullptr) == TS_E_NOLOCK,
			"Retired lock-free status or the existing pointer/lock failure precedence changed.");
		require(_idleFinalized && _lock == NONE && _lockAsync == NONE && _deferredLock == NONE && !_activeTextStoreSinkGeneration &&
			!_textStoreDrainScheduled && !_processingTextStoreQueues && !_drainingTextStoreQueues && !_fromNotifyQueue &&
			msgq.empty() && notifyq.empty() && !IsComposing(), "A retired text-service callback retained a lock, queue, origin or composition.");
		return 1;
	}
#endif

	bool ScintillaWinUI::ReadTextRange(LONG start, LONG end, std::wstring &text)
	{
		return TextStoreConversions::ReadTextRange(start, end, text, [this](auto... arguments) {
			return GetText(arguments...);
		});
	}

	IFACEMETHODIMP ScintillaWinUI::GetText(LONG acpStart, LONG acpEnd, WCHAR *pchPlain, ULONG cchPlainReq, ULONG *pcchPlainRet, TS_RUNINFO *prgRunInfo, ULONG cRunInfoReq, ULONG *pcRunInfoRet, LONG *pacpNext)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (pcchPlainRet) *pcchPlainRet = 0;
			if (pcRunInfoRet) *pcRunInfoRet = 0;
			if (pacpNext) *pacpNext = 0;
			if (_lock == NONE) return TS_E_NOLOCK;
			if (!pcchPlainRet || !pcRunInfoRet || !pacpNext ||
				(cchPlainReq && !pchPlain) || (cRunInfoReq && !prgRunInfo)) return E_INVALIDARG;
			if (_idleFinalized) return RO_E_CLOSED;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (_textStoreFault == 14) throw std::bad_alloc();
			if (_textStoreFault == 15) winrt::throw_hresult(E_ABORT);
#endif
			LONG lastAcp = 0;
			if (!TextStoreConversions::TryAcp(DocPositionToAcp(pdoc->Length()), lastAcp)) return TS_E_INVALIDPOS;
			if (acpEnd == -1) acpEnd = lastAcp;
			if (!TextStoreConversions::ValidRange(acpStart, acpEnd, lastAcp)) return TS_E_INVALIDPOS;
			const bool plainRequested = cchPlainReq != 0;
			const bool runsRequested = cRunInfoReq != 0;
			if (acpStart == acpEnd || (!plainRequested && !runsRequested)) { *pacpNext = acpStart; return S_OK; }

			// ACPs may name either half of a surrogate pair, including at EOF.
			bool withinPair = false;
			auto position = AcpToDocPosition(acpStart, &withinPair);
			ULONG skip = withinPair ? 1 : 0;
			if (withinPair) position = pdoc->NextPosition(position, -1);
			const UINT codePage = CodePageOfDocument();
			const ULONG budget = plainRequested ? std::min<ULONG>(128, cchPlainReq) : 128;
			ULONG consumed = 0, plainCount = 0, runCount = 0;
			while (consumed < static_cast<ULONG>(acpEnd - acpStart) && consumed < budget && position < pdoc->Length()) {
				// NextPosition counts CR/LF separately, as ACP conversion does.
				const auto following = pdoc->NextPosition(position, 1);
				const auto bytes = following - position;
				if (bytes <= 0 || bytes > UTF8MaxBytes) return E_FAIL;
				std::array<char, UTF8MaxBytes> raw{};
				pdoc->GetCharRange(raw.data(), position, bytes);
				std::array<WCHAR, 2> wide{};
				const auto units = MultiByteToWideChar(codePage, 0, raw.data(), static_cast<int>(bytes), wide.data(), static_cast<int>(wide.size()));
				if (units <= 0 || skip >= static_cast<ULONG>(units)) return E_FAIL;
				const ULONG take = std::min({static_cast<ULONG>(units) - skip,
					static_cast<ULONG>(acpEnd - acpStart) - consumed, budget - consumed});
				const auto type = vs.styles[pdoc->StyleIndexAt(position)].IsProtected() ? TS_RT_HIDDEN : TS_RT_PLAIN;
				if (runsRequested) {
					if (!runCount || prgRunInfo[runCount - 1].type != type) {
						if (runCount == cRunInfoReq) break;
						prgRunInfo[(runCount)++] = {0, type};
					}
					prgRunInfo[runCount - 1].uCount += take;
				}
				// GetText returns visible and hidden text. Only TS_RT_OPAQUE
				// runs, which this store does not emit, lack plain-buffer data.
				if (plainRequested) {
					std::copy_n(wide.data() + skip, take, pchPlain + plainCount);
					plainCount += take;
				}
				consumed += take;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
				if (_textStoreFault == 18) winrt::throw_hresult(E_ABORT);
#endif
				position = following;
				skip = 0;
			}
			*pcchPlainRet = plainCount;
			*pcRunInfoRet = runCount;
			*pacpNext = acpStart + consumed;
			return S_OK;
		});
	}

	bool ScintillaWinUI::TryTextStoreReplacement(Sci::Position documentLength, LONG start, LONG end, ULONG length,
		TextStoreConversions::Replacement &result)
	{
		return TextStoreConversions::TryInputReplacement(*pdoc, sel, inOverstrike, documentLength, start, end, length,
			[this](LONG acp, bool *withinSurrogatePair) { return AcpToDocPosition(acp, withinSurrogatePair); }, result);
	}

	IFACEMETHODIMP ScintillaWinUI::SetText(DWORD /*dwFlags*/, LONG acpStart, LONG acpEnd, const WCHAR *pchText, ULONG cch, TS_TEXTCHANGE *pChange)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (pChange) *pChange = {};
			TextStoreConversions::TextChangeResult result{};
			const auto hr = SetTextWithResult(acpStart, acpEnd, pchText, cch, result, true);
			if (SUCCEEDED(hr) && pChange) *pChange = result.change;
			return hr;
		});
	}

	HRESULT ScintillaWinUI::SetTextWithResult(LONG acpStart, LONG acpEnd, const WCHAR *pchText, ULONG cch,
		TextStoreConversions::TextChangeResult &result, bool trackMultiEcho, std::array<LONG, 2> *outside)
	{
		// Todo: Problem with inserting characters like Right Single Quotation Mark
		// Todo: Problems with Cyrillic Small Letter Short I (cursor in wrong spot + same problem as above)

		if (!pchText && cch != 0)
		{
			return E_POINTER;
		}
		const auto access = TextStoreWriteAccess();
		if (FAILED(access)) return access;
		_multiInsert = 0;
		_multiCorrect = 0;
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
		const auto endPos{ acpStart == acpEnd ? startPos : AcpToDocPosition(acpEnd) };

		const auto utf16Len{ pdoc->CountUTF16(startPos, endPos) + replacement.overwritten };
		// An IME may leave the caret at the end, then replace or clear the
		// preceding preedit. Never extend this to unrelated document text.
		const bool rowInput = _tsfCore && _coreTextComposition && sel.IsRectangular() && !SelectionContainsProtected();
		const bool continuing = rowInput && InRectangularPreedit(acpStart, acpEnd);
		// A collapsed overtype consumes one grapheme. Do not count its
		// remaining code units as part of the untouched preedit suffix.
		Sci::Position consumed = 0;
		if (continuing && inOverstrike && acpStart == acpEnd && cch &&
			startPos < pdoc->Length() && !pdoc->IsPositionInLineEnd(startPos)) {
			const auto step = CharacterStep(startPos, 1);
			consumed = pdoc->CountUTF16(startPos, startPos + (step == 1 ? pdoc->LenChar(startPos) : step));
		}
		const bool retarget = startPos != sel.RangeMain().Start().Position() || endPos != sel.RangeMain().End().Position();
		if (!cch && continuing && retarget && !SelectRectangularInput(startPos, endPos)) return TS_E_INVALIDPOS;
		TextInputNotification mutation(*this, false);
		mutation.outside = outside;
		mutation.rectangularPreeditRanges = continuing;
		Sci::Position actualEnd{ replacement.end };
		LONG canonicalEnd = replacement.end;
		std::int64_t insertedUnits = cch;
		if (cch == 0)
		{
			if (_tsfCore && sel.IsRectangular() && startPos < endPos && !SelectionContainsProtected() &&
				startPos == sel.RangeMain().Start().Position() && endPos == sel.RangeMain().End().Position()) {
				if (!ClearSelection(true)) return E_FAIL;
				actualEnd = DocPositionToAcp(sel.MainCaret());
			} else {
				pdoc->DeleteChars(startPos, endPos - startPos);
				if (mutation.changed && mutation.valid) actualEnd = mutation.lastAcp;
			}
		}
		else
		{
			std::wstring_view input{pchText, cch};
			std::wstring canonical;
			if (pdoc->eolMode == EndOfLine::Cr && input.find(L'\n') != std::wstring_view::npos) {
				canonical = TextStoreConversions::CanonicalInput(input, acpStart);
				input = canonical;
				insertedUnits = static_cast<std::int64_t>(input.size());
				// TryTextStoreReplacement already checked the longer raw endpoint.
				canonicalEnd = acpStart + static_cast<LONG>(input.size());
			}
			const auto text{ EncodeWString(input) };
			// Legacy font encoding can differ from document geometry (CP0
			// with a DBCS charset). Use the actual encoded document units.
			// UTF8 conversion preserves the input's UTF16 width without a scan.
			if (pdoc->dbcsCodePage != CpUtf8)
				insertedUnits = static_cast<std::int64_t>(TextStoreConversions::CountDocumentUnits(pdoc->dbcsCodePage, text));
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (_textStoreFault == 2) winrt::throw_hresult(E_ABORT);
#endif
			// ACP admission counts UTF-16 units. Check encoded bytes before
			// InsertCharacter clears a selection or overwrites a grapheme.
			auto byteLength = pdoc->Length();
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (_textStoreFault == 22) byteLength = INT32_MAX - 1;
#endif
			if (!pdoc->IsLarge()) {
				// A rectangle is projected from its corners, even with just one row.
				if (sel.Count() == 1 && (continuing || sel.selType == Selection::SelTypes::stream) &&
					(retarget || !sel.RangeMain().Start().VirtualSpace())) {
					const auto room = INT32_MAX - byteLength;
					if (text.size() > static_cast<size_t>(room + (endPos - startPos)) &&
						(!inOverstrike || startPos != endPos || startPos >= pdoc->Length() || pdoc->IsPositionInLineEnd(startPos) ||
							text.size() > static_cast<size_t>(room + DeletionStep(startPos, 1))))
						return TS_E_INVALIDPOS;
				} else if (!sel.PasteFits(byteLength, text.size(), true)) {
					return TS_E_INVALIDPOS;
				}
			}
			// Keep row anchors if the request already describes our selection.
			if (retarget) {
				if (continuing) {
					if (!SelectRectangularInput(startPos, endPos)) return TS_E_INVALIDPOS;
				} else {
					SetTextStoreSelection(startPos, endPos);
				}
			}
			InsertCharacter(text, Scintilla::CharacterSource::DirectInput);
			// Rectangle islands coalesce into one insertion per row, and
			// overtype also deletes at empty row carets. Use the completed edit,
			// not a forecast based on how many selection ranges it started with.
			actualEnd = mutation.changed && mutation.valid && sel.MainCaret() == mutation.lastPosition ?
				mutation.lastAcp : DocPositionToAcp(sel.MainCaret());
		}

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		// Reach the real failed-publication branch without allocating a >2 GiB document.
		if (_textStoreFault == 5) actualEnd = -1;
#endif
		if (!TextStoreConversions::TryTextChange(documentLength, acpEnd, actualEnd, utf16Len, insertedUnits, result)) return E_FAIL;
		if (mutation.changed)
		{
			if (!mutation.valid) return E_FAIL;
			result.change = mutation.change;
			if (sel.Count() == 1 && cch != 0) result.insertionStart = std::min(mutation.lastStart, result.insertionEnd);
		}
		else
		{
			result.change = {result.insertionEnd, result.insertionEnd, result.insertionEnd};
			result.insertionStart = result.insertionEnd;
		}
		mutation.Finish();
		if (_tsfCore && _coreTextComposition) {
			auto &composition = *_coreTextComposition;
			// Preserve the untouched prefix and suffix of a multi-step preedit.
			// The main row may have shifted because earlier rows also changed.
			LONG first = result.insertionStart, last = result.insertionEnd;
			if (continuing) {
				LONG prefix{}, suffix{};
				if (TextStoreConversions::TryAcpAdd(first, composition.inputStart - acpStart, prefix) &&
					TextStoreConversions::TryAcpAdd(last, std::max<int64_t>(0, composition.inputEnd - acpEnd - consumed), suffix)) {
					first = prefix;
					last = suffix;
				}
			}
			composition.inputStart = first;
			composition.inputEnd = rowInput && sel.selType == Selection::SelTypes::thin && sel.Empty() ? last : first;
		}
		// InsertTextAtSelection publishes shifted endpoints itself. Only the
		// SetText protocol needs a later unadjusted selection echo corrected.
		// When CRLF folding alone shortened the insertion, its raw endpoint
		// may be a valid ACP in the trailing text. Honor that position. Keep
		// the raw echo fallback beyond EOF and for actual secondary shifts.
		if (trackMultiEcho && cch != 0 && (canonicalEnd == replacement.end ||
			actualEnd != canonicalEnd || replacement.end > DocPositionToAcp(pdoc->Length())))
		{
			_multiInsert = replacement.end;
			_multiCorrect = actualEnd - _multiInsert;
		}
#ifdef EnableTsfDebugMessages
		DebugOut(L"SetText, Start: %d, Old End: %d, New End: %d\n", result.change.acpStart, result.change.acpOldEnd, result.change.acpNewEnd);
#endif

		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::GetFormattedText(LONG, LONG, IDataObject **data)
	{
		if (data) *data = nullptr;
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::GetEmbedded(LONG, const GUID &, const IID &, IUnknown **object)
	{
		if (object) *object = nullptr;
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

	IFACEMETHODIMP ScintillaWinUI::InsertEmbedded(DWORD /*dwFlags*/, LONG /*acpStart*/, LONG /*acpEnd*/, IDataObject *pDataObject, TS_TEXTCHANGE *pChange)
	{
		if (pChange) *pChange = {};
		if (!pDataObject)
		{
			return E_INVALIDARG;
		}
		// We don't support embedded objects
		return TS_E_FORMAT;
	}

	IFACEMETHODIMP ScintillaWinUI::InsertTextAtSelection(DWORD dwFlags, const WCHAR *pchText, ULONG cch, LONG *pacpStart, LONG *pacpEnd, TS_TEXTCHANGE *pChange)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (pChange) *pChange = {};
			if (pacpStart) *pacpStart = 0;
			if (pacpEnd) *pacpEnd = 0;
			const bool queryOnly = (dwFlags & TS_IAS_QUERYONLY) != 0;
			if (!queryOnly && !pChange) return E_POINTER;
			if (queryOnly || !(dwFlags & TS_IAS_NOQUERY))
			{
				if (!pacpStart || !pacpEnd)
					return E_POINTER;
			}
			if (_idleFinalized) return RO_E_CLOSED;
			if (queryOnly ? _lock == NONE : _lock != READWRITE) return TS_E_NOLOCK;
			if (dwFlags & ~(TS_IAS_QUERYONLY | TS_IAS_NOQUERY) ||
				(queryOnly && (dwFlags & TS_IAS_NOQUERY))) return E_INVALIDARG;
			if (!queryOnly)
			{
				const auto access = TextStoreWriteAccess();
				if (FAILED(access)) return access;
				if (pdoc->IsReadOnly()) return TS_E_READONLY;
			}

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

			if (queryOnly)
			{
				// Query only, return data
				*pacpStart = acpResultStart;
				*pacpEnd = acpResultEnd;
				return S_OK;
			}
			if (!pchText && cch != 0)
			{
				return E_POINTER;
			}
			TextStoreConversions::TextChangeResult result{};
			hr = SetTextWithResult(acpResultStart, acpResultEnd, pchText, cch, result, false);

			if (hr != S_OK)
				return hr;

			if (!(dwFlags & TS_IAS_NOQUERY) && pChange)
			{
				SelectionPosition position(AcpToDocPosition(result.insertionEnd));
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
				if (_textStoreFault == 3) winrt::throw_hresult(E_ABORT);
#endif
				if (position.Position() == sel.MainCaret())
					position.SetTrailingEdge(sel.RangeMain().caret.TrailingEdge());
				SetEmptySelection(position);
			}
			*pChange = result.change;
			if (!(dwFlags & TS_IAS_NOQUERY))
			{
				*pacpStart = result.insertionStart;
				*pacpEnd = result.insertionEnd;
			}
			return hr;
		});
	}

	IFACEMETHODIMP ScintillaWinUI::InsertEmbeddedAtSelection(DWORD, IDataObject *, LONG *start, LONG *end, TS_TEXTCHANGE *change)
	{
		if (start) *start = 0;
		if (end) *end = 0;
		if (change) *change = {};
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

	IFACEMETHODIMP ScintillaWinUI::FindNextAttrTransition(LONG, LONG, ULONG, const TS_ATTRID *, DWORD, LONG *next, BOOL *found, LONG *offset)
	{
		if (next) *next = 0;
		if (found) *found = FALSE;
		if (offset) *offset = 0;
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::RetrieveRequestedAttrs(ULONG, TS_ATTRVAL *, ULONG *fetched)
	{
		if (fetched) *fetched = 0;
		return E_NOTIMPL; // Not implemented
	}

	IFACEMETHODIMP ScintillaWinUI::GetEndACP(LONG *pacp)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (pacp) *pacp = 0;
			if (!pacp)
			{
				return E_POINTER;
			}
			if (_lock == NONE)
			{
				return TS_E_NOLOCK;
			}
			if (_idleFinalized) return RO_E_CLOSED;
			if (!TextStoreConversions::TryAcp(DocPositionToAcp(pdoc->Length()), *pacp)) return TS_E_INVALIDPOS;
			return S_OK;
		});
	}

	IFACEMETHODIMP ScintillaWinUI::GetActiveView(TsViewCookie *pvcView)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (pvcView) *pvcView = 0;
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
			if (_idleFinalized) return RO_E_CLOSED;
			return S_OK;
		});
	}

	IFACEMETHODIMP ScintillaWinUI::GetACPFromPoint(TsViewCookie /*vcView*/, const POINT */*ptScreen*/, DWORD /*dwFlags*/, LONG *pacp)
	{
		if (pacp) *pacp = 0;
		// The legacy desktop TSF point-query interface is not implemented by
		// this UWP backend. CoreText layout requests and UIA use XAML transforms.
		return E_NOTIMPL;
	}

	IFACEMETHODIMP ScintillaWinUI::GetTextExt(TsViewCookie vcView, LONG acpStart, LONG acpEnd, RECT *prc, BOOL *pfClipped)
	{
		WinUIEditor::Wrapper::WindowBounds windowBounds;
		return QueryTextExtent(vcView, acpStart, acpEnd, prc, pfClipped, windowBounds);
	}

	HRESULT ScintillaWinUI::QueryTextExtent(TsViewCookie vcView, LONG acpStart, LONG acpEnd, RECT *prc, BOOL *pfClipped, WinUIEditor::Wrapper::WindowBounds &windowBounds)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (prc) *prc = {};
			if (pfClipped) *pfClipped = FALSE;
			if (vcView != 0 || prc == 0 || pfClipped == 0)
			{
				return E_INVALIDARG;
			}
			if (_lock == NONE)
			{
				return TS_E_NOLOCK;
			}
			if (_idleFinalized) return RO_E_CLOSED;
			if (!_mainWrapper->IsDrawingVisible()) return TS_E_NOLAYOUT;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (_textStoreFault == 16) throw std::bad_alloc();
#endif
			if (!TextStoreConversions::ValidRange(acpStart, acpEnd, DocPositionToAcp(pdoc->Length())))
				return TS_E_INVALIDPOS;
			bool clipped = false;
			const auto rectangles = AutomationRangeRectangles(AcpToDocPosition(acpStart), AcpToDocPosition(acpEnd), &clipped);
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (_textStoreFault == 17) winrt::throw_hresult(E_ABORT);
#endif
			if (rectangles.empty()) return TS_E_NOLAYOUT;
			// TSF accepts a single enclosing box; UIA exposes each visual island.
			auto bounds = rectangles.front();
			for (const auto &rectangle : rectangles) {
				bounds.left = std::min(bounds.left, rectangle.left);
				bounds.top = std::min(bounds.top, rectangle.top);
				bounds.right = std::max(bounds.right, rectangle.right);
				bounds.bottom = std::max(bounds.bottom, rectangle.bottom);
			}
			if (!_mainWrapper->TransformToScreen(bounds, windowBounds)) return TS_E_NOLAYOUT;
			RECT result{};
			if (!TextStoreConversions::EnclosingRect(bounds.left, bounds.top, bounds.right, bounds.bottom, result)) return TS_E_NOLAYOUT;
			*prc = result;
			*pfClipped = clipped ? TRUE : FALSE;
			return S_OK;
		});
	}

	IFACEMETHODIMP ScintillaWinUI::GetScreenExt(TsViewCookie vcView, RECT *prc)
	{
		WinUIEditor::Wrapper::WindowBounds windowBounds;
		return QueryScreenExtent(vcView, prc, windowBounds);
	}

	HRESULT ScintillaWinUI::QueryScreenExtent(TsViewCookie vcView, RECT *prc, WinUIEditor::Wrapper::WindowBounds &windowBounds)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (prc) *prc = {};
			if (vcView != 0 || prc == 0)
			{
				return E_INVALIDARG;
			}
			if (_lock == NONE)
			{
				return TS_E_NOLOCK;
			}

			if (_idleFinalized) return RO_E_CLOSED;
			if (!_mainWrapper->IsDrawingVisible()) return TS_E_NOLAYOUT;
			auto pr{ GetTextRectangle() };
			if (pr.Empty()) return TS_E_NOLAYOUT;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (_textStoreFault == 13) winrt::throw_hresult(E_ABORT);
#endif
			if (!_mainWrapper->TransformToScreen(pr, windowBounds)) return TS_E_NOLAYOUT;
			if (!TextStoreConversions::EnclosingRect(pr.left, pr.top, pr.right, pr.bottom, *prc)) return TS_E_NOLAYOUT;

			return S_OK;
		});
	}

	IFACEMETHODIMP ScintillaWinUI::OnEndComposition(ITfCompositionView */*pComposition*/)
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
			if (_compositionCount) --_compositionCount;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (_textStoreFault == 4) winrt::throw_hresult(E_ABORT);
#endif
			if (!_compositionCount) CompleteCoreTextComposition();
	#ifdef EnableTsfDebugMessages
			DebugOut(L"OnEndComposition\n");
	#endif
			//ImeEndComposition(); // Todo: Maybe
			return S_OK;
		});
	}

	IFACEMETHODIMP ScintillaWinUI::OnStartComposition(ITfCompositionView */*pComposition*/, BOOL *pfOk)
	{
		if (!pfOk) return E_INVALIDARG;
		*pfOk = FALSE;
		if (_idleFinalized) return RO_E_CLOSED;
		++_compositionCount;
#ifdef EnableTsfDebugMessages
		DebugOut(L"OnStartComposition\n");
#endif
		*pfOk = TRUE;
		//view.imeCaretBlockOverride = true;
		return S_OK;
	}

	IFACEMETHODIMP ScintillaWinUI::OnUpdateComposition(ITfCompositionView */*pComposition*/, ITfRange */*pRangeNew*/)
	{
		if (_idleFinalized) return RO_E_CLOSED;
#ifdef EnableTsfDebugMessages
		DebugOut(L"OnUpdateComposition\n");
#endif
		return S_OK;
	}

	Sci::Position ScintillaWinUI::AcpToDocPosition(Sci::Position acp, bool *acpWithinSurrogatePair)
	{
		// The maintained line index describes UTF-8 only. Legacy single-byte
		// and DBCS documents count one ACP per character, across every line.
		if (!IsUnicodeMode())
		{
			if (acpWithinSurrogatePair) *acpWithinSurrogatePair = false;
			return pdoc->GetRelativePositionUTF16(0, acp);
		}
		const Sci::Line line{ pdoc->LineFromPositionIndex(acp, Scintilla::LineCharacterIndexType::Utf16) };
		Sci::Position c{ pdoc->IndexLineStart(line, Scintilla::LineCharacterIndexType::Utf16) };
		Sci::Position p{ pdoc->LineStart(line) };

		if (acp - c >= 4096 && FlagSet(pdoc->LineCharacterIndex(), LineCharacterIndexType::Utf16)) {
			const auto endAcp = pdoc->IndexLineStart(line + 1, LineCharacterIndexType::Utf16);
			const auto endByte = pdoc->LineStart(line + 1);
			if (acp <= endAcp && endByte - p == endAcp - c) {
				if (acpWithinSurrogatePair) *acpWithinSurrogatePair = false;
				return p + (acp - c);
			}
			if (acp <= endAcp && endAcp - acp < 4096) {
				// GetRelativePositionUTF16 represents a surrogate midpoint
				// inside its scalar. TSF wants the next boundary and a flag.
				const auto raw = pdoc->GetRelativePositionUTF16(endByte, acp - endAcp);
				if (raw >= p) {
					const auto rounded = pdoc->MovePositionOutsideChar(raw, 1, false);
					if (acpWithinSurrogatePair) *acpWithinSurrogatePair = raw != rounded;
					return rounded;
				}
			}
		}

		// A single non-ASCII scalar disables the whole-line shortcut. Skip
		// contiguous ASCII spans without moving the gap or crossing the target.
		const auto source = pdoc->AllView();
		while (c < acp)
		{
			const auto offset = static_cast<size_t>(p);
			if (acp - c >= 64 && offset < source.length && UTF8IsAscii(source.CharAt(offset))) {
				const auto limit = offset < source.length1 ? source.length1 : source.length;
				const auto count = std::min(limit - offset, static_cast<size_t>(acp - c));
				const auto ascii = static_cast<Sci::Position>(ASCIIPrefixLength({source.ContiguousData(offset, count), count}));
				c += ascii;
				p += ascii;
				continue;
			}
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
		if (!IsUnicodeMode()) return pdoc->CountUTF16(0, docPosition);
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
		if (reason == TickReason::widen) return _widenTimer.IsEnabled();
		return GetTimerForReason(reason).IsEnabled();
	}

	bool ScintillaWinUI::CanRunVisualTimers() const noexcept
	{
		return !_idleFinalized && !_idleSuspended && _mainWrapper->IsDrawingVisible();
	}

	void ScintillaWinUI::FineTickerStart(TickReason reason, int millis, int /*tolerance*/)
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (_textStoreDeferredProbe)
			_textStoreDeferredProbe->visualAttempts |= reason == TickReason::caret ? 1U : reason == TickReason::widen ? 2U : 0U;
#endif
		if (!CanRunVisualTimers())
		{
			if (!_idleFinalized && reason == TickReason::widen)
				_redrawPendingLeadingLayouts |= pendingWidthMeasure != WidthMeasure::none;
			return;
		}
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
			const bool release = reservedWrapLine &&
				(end > 0 || !verticalScrollBarVisible || vs.wrap.state != Wrap::Word || !wrapPending.NeedsWrap() ||
				 _committingDocumentPointer || *reservedWrapLine >= pdoc->LinesTotal() || !pcs->GetVisible(*reservedWrapLine));
			if (release || _mainWrapper->VerticalScrollBarMaximum() != end || _mainWrapper->VerticalScrollBarViewportSize() != page ||
				_mainWrapper->VerticalScrollBarMinimum() != 0) {
				_mainWrapper->VerticalScrollBarViewportSize(page);
				_mainWrapper->VerticalScrollBarMinimum(0);
				_mainWrapper->VerticalScrollBarMaximum(end);
				// RangeBase retains an unclamped Value even while its getter is zero.
				// Publish the model with the new range, including when it collapses,
				// so a later expansion cannot resurrect an obsolete thumb position.
				_mainWrapper->VerticalScrollBarValue(std::clamp(
					topLine + verticalOffset / geometry.RowHeight(), 0.0, end));
				if (release) reservedWrapLine.reset();
				_mainWrapper->VerticalScrollBarVisible(end > 0 || reservedWrapLine);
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
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		// One-shot post-commit fault for the actual attachment regression.
		if (_textStoreFault == 21) { _textStoreFault = 0; winrt::throw_hresult(E_ABORT); }
#endif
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
		const std::wstring wsText = DecodeDocumentText(s);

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

		try
		{
			if (!CanPasteText()) co_return;
			co_await PasteContentAsync(winrt::Windows::ApplicationModel::DataTransfer::Clipboard::GetContent());
		}
		catch (winrt::hresult_error const &)
		{
			co_return;
		}
	}

	bool ScintillaWinUI::CanPasteText() const noexcept
	{
		return !_idleFinalized && !HasTextStoreLock() && !pdoc->IsReadOnly() && _mainWrapper->IsEnabled();
	}

	winrt::Windows::Foundation::IAsyncAction ScintillaWinUI::PasteContentAsync(
		winrt::Windows::ApplicationModel::DataTransfer::DataPackageView content)
	{
		auto lifetime = get_strong();
		if (!CanPasteText() || !content.Contains(winrt::Windows::ApplicationModel::DataTransfer::StandardDataFormats::Text())) co_return;
		const auto document = pdoc;
		const auto attachment = _documentAttachmentGeneration;
		const auto revision = _documentRevision;
		const auto ranges = sel.RangesCopy();
		const auto main = sel.Main();
		const auto shape = sel.selType;
		const auto rectangular = sel.RectangularCopy();
		const auto paste = co_await content.GetTextAsync();
		if (!CanPasteText() || pdoc != document || attachment != _documentAttachmentGeneration || revision != _documentRevision ||
			sel.Main() != main || sel.selType != shape || sel.Count() != ranges.size() || !(sel.RectangularCopy() == rectangular)) co_return;
		for (size_t index = 0; index < ranges.size(); ++index)
			if (!(sel.Range(index) == ranges[index])) co_return;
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
		if (!CanPasteText()) return;
		if (text.size() > INT32_MAX)
			winrt::throw_hresult(HRESULT_FROM_WIN32(ERROR_IMPLEMENTATION_LIMIT));
		auto str{ EncodeWString(text) };
		if (!text.empty() && str.empty())
			winrt::throw_hresult(HRESULT_FROM_WIN32(ERROR_IMPLEMENTATION_LIMIT));
		const bool revealInput = !str.empty() && sel.Count() == 1 && !sel.IsRectangular() &&
			(sel.Empty() || !BidirectionalR2L());
		if (convertPastes) str = Document::TransformLineEnds(str, pdoc->eolMode);
		const bool each = multiPasteMode == MultiPaste::Each;
		if (!sel.PasteFits(pdoc->Length(), str.size(), each))
			winrt::throw_hresult(HRESULT_FROM_WIN32(ERROR_IMPLEMENTATION_LIMIT));
		UndoGroup ug(pdoc);
		// InsertPaste replaces one independent range at a time. Clearing
		// them all first can strand a deletion if a Modified observer moves
		// the caret. Rectangles and touching ranges still need the shared
		// deletion pass to project rows and coalesce duplicate anchors.
		ReplacementAnchors anchors;
		bool prepare = sel.IsRectangular() || sel.Empty() || (!each && sel.Count() > 1);
		bool inspectRanges = !prepare;
		// Padding requires collapsed spans, but the first BeforeInsert or
		// BeforeDelete then sees only the inner columns. Correct the group's
		// existing undo entry even when an observer interrupts the paste.
		struct PasteSelection {
			ScintillaWinUI &owner;
			Document *document;
			int start;
			std::string original;
			~PasteSelection() noexcept {
				if (original.empty() || owner.pdoc != document || !owner.modelState ||
					document->UndoCurrent() <= start) return;
				auto &stack = owner.modelState->historyForUndo.stack;
				if (auto entry = stack.find(start + 1); entry != stack.end())
					entry->second.selection = std::move(original);
			}
		} undoSelection{*this, pdoc, pdoc->UndoCurrent(), {}};
		if (each && !sel.IsRectangular() && sel.Count() > 1) {
			// Purely virtual spans replace at their inner column. Collapse
			// them before padding can turn them into real selected text.
			for (size_t i = 0; i < sel.Count(); ++i) {
				auto &range = sel.Range(i);
				if (!range.Length() && range.End().VirtualSpace()) {
					if (!range.Empty() && undoSelection.original.empty() && pdoc->IsCollectingUndo() &&
						FlagSet(undoSelectionHistoryOption, UndoSelectionHistoryOption::Enabled))
						undoSelection.original = sel.ToString();
					range.MinimizeVirtualSpace();
					inspectRanges = true;
				}
			}
		}
		if (inspectRanges && sel.Count() > 1) {
			const auto order = SelectionOrder();
			for (size_t i = 0; i < order.size(); ++i) {
				// Realizing virtual space may rewrite the entire indentation,
				// collapsing pending ranges on the same line.
				const auto range = sel.Range(order[i]);
				const bool touching = i && sel.Range(order[i - 1]).End().Position() >= range.Start().Position();
				prepare |= range.End().VirtualSpace() || touching;
				// An insertion consumes other carets' virtual columns at
				// the same byte, and a deletion there clears them. Pad to
				// the outermost column once before either operation.
				if (touching && !str.empty() && range.Empty() && range.caret.VirtualSpace()) {
					if (i + 1 < order.size()) {
						const auto &next = sel.Range(order[i + 1]);
						if (next.Empty() && next.caret.Position() == range.caret.Position()) continue;
					}
					// Padding proceeds in ascending order, so it cannot move
					// earlier anchors. Subsequent deletions track them together
					// with the real ranges in ClearSelection.
					if (anchors.empty()) anchors.reserve(order.size());
					const auto revision = selectionRevision;
					anchors.push_back(RealizeVirtualSpace(range.caret.Position(), range.caret.VirtualSpace(), true));
					if (revision != selectionRevision || sel.Count() != order.size()) {
						CompleteInterruptedReplacement(anchors, str);
						return;
					}
				}
			}
		}
		// Padding is already an edit even if every range is a caret. Keep
		// its insertion anchors until the corresponding text is in place.
		auto *pending = prepare && !str.empty() && (!anchors.empty() || !sel.Empty()) ? &anchors : nullptr;
		if (prepare && !ClearSelection(each, pending, str)) {
			CompleteInterruptedReplacement(anchors, str);
			return;
		}

		const auto initialSel{ sel.RangeMain() }; // Intentional copy
		InsertPaste(str, pending);

		if (!prepare || (each && !(initialSel == sel.RangeMain())))
		{
			ClaimSelection();
		}

		Redraw();

		// The below is normally called immediately after paste, but it is duplicated here so it can happen after the async paste
		if ((caretSticky == CaretSticky::Off) || (caretSticky == CaretSticky::WhiteSpace))
		{
			SetLastXChosen();
		}
		if (revealInput) RevealInputCaret();
		else EnsureCaretVisible();
	}

	void ScintillaWinUI::ClaimSelection()
	{
		if (_idleFinalized) return;
		// RestoreSelection can run inside Undo/Redo. A caret in newly
		// inserted text is invalid to TSF until it knows the new length.
		// CoreText receives the final range with NotifyTextChanged.
		if (_textInputNotification && (_textInputNotification->batch || _textInputNotification->deferSelection)) {
			_textInputNotification->selectionPending = true;
			return;
		}
		// TSF already knows the selection it is setting. Echoing that change
		// during TextUpdating can invalidate the next queued keyboard update.
		if (_lock != NONE) return;
		// Windows does not have a primary selection
		NOTEPADS_EDITOR_TRACE(notifySelection, SelectionNotify);
		if (_tsfCore)
		{
			LONG start = 0, end = 0;
			if (!TextStoreConversions::TryAcpRange(DocPositionToAcp(SelectionStart().Position()),
				DocPositionToAcp(SelectionEnd().Position()), start, end)) return;
			_editContext.NotifySelectionChanged({ start, end });
		}
		else
		{
			//TSF:  The selection has changed - notify the sink, if there's no lock held.
			if (const auto sink = _tfTextStoreACPSink; sink && _lock == NONE && (_textStoreSinkMask & TS_AS_SEL_CHANGE))
			{
#ifdef EnableTsfDebugMessages
				DebugOut(L"OnSelectionChange\n");
#endif
				sink->OnSelectionChange();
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
		if (_idleFinalized) return;
		if (_lock != NONE)
		{
			// Todo: notification queue might defeat the point of "before" notifications
			notifyq.push(std::make_unique<NotifyMessage>(static_cast<uptr_t>(GetCtrlID()), scn, _fromNotifyQueue && _shouldNotifyTsf, _pendingTextChange));
		}
		else
		{
			ProcessNotifyMessage(static_cast<uptr_t>(GetCtrlID()), scn, _shouldNotifyTsf, _pendingTextChange);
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
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (_probeSelectionCapture) {
			_probeSelectionCapture = on;
			return;
		}
#endif
		_mainWrapper->SetMouseCapture(on);
	}

	bool ScintillaWinUI::HaveMouseCapture()
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (_probeSelectionCapture) return true;
#endif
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
		std::wstring ws = DecodeDocumentText(encoded);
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
			auto wrapper = std::static_pointer_cast<WinUIEditor::CallTipWrapper>(_mainWrapper->CreateCallTipWindow(rc, get_strong()));
			wrapper->SetRetired([weak = get_weak()](WinUIEditor::Wrapper const *retired) {
				if (const auto owner = weak.get()) owner->ForgetCallTipWindow(retired);
			});
			_callTipWrapper = std::move(wrapper);
			ct.wCallTip = _callTipWrapper.get();
			//ct.wDraw = ...; // Todo: decide if wDraw is needed and/or harmful
		}
	}

	void ScintillaWinUI::AddToPopUp(const char */*label*/, int /*cmd*/, bool /*enabled*/)
	{
	}

	void ScintillaWinUI::DpiChanged()
	{
		if (_idleFinalized) return;
		CancelSmoothScroll();
		const double scale = _mainWrapper->LogicalDpi() / 96.0;
		// The preferred column is stored in device pixels. Preserve its DIP
		// distance on first attachment and when moving between display scales.
		if (lastXChosen) lastXChosen->offset *= scale / viewportScale;
		viewportScale = scale;
		_mainWrapper->AdjustCallTipPadding(ct);

		InvalidateStyleRedraw();
	}

	void ScintillaWinUI::BeforeWidthChange()
	{
		// A hidden host releases its visible layouts. Querying an offscreen
		// caret there can rebuild an entire uncached paragraph on every resize.
		// SetWrapMode already captured the caret against the unwrapped row.
		// Do not measure it again with the invalidated, pre-arrange width.
		if (!_idleFinalized && !reservedWrapLine && Wrapping() && view.RetainsVisibleLayouts()) RememberVisibleCaret();
	}

	void ScintillaWinUI::SizeChanged(int oldWidth, int oldHeight)
	{
		if (_idleFinalized) return;
		CancelSmoothScroll();
		_layoutScrollBars = _mainWrapper->ScrollBarVisibility();
		// The hint was measured before arrange. A much larger viewport may
		// fit the paragraph at full width but overflow with the bar present.
		// Allow for the horizontal bar disappearing on a normal wrap.
		if (reservedWrapLine && (_mainWrapper->Width() > oldWidth ||
			_mainWrapper->Height() - oldHeight > std::max(oldHeight / 2, 2 * vs.lineHeight)))
			CancelWrapReservation();
		ChangeSize();
		if (_viewportRestore || _revealCaretAfterReflow) Redraw();
		// Maximizing can finish with a second, height-only layout pass.
		// When rows have not reflowed the previous vertical position is still
		// valid, but the shorter viewport may cut through the caret row.
		else if (oldHeight > _mainWrapper->Height() && oldWidth > 0 &&
			(oldWidth == _mainWrapper->Width() || !Wrapping()))
			KeepCaretRowVisible(oldWidth, oldHeight);
	}

	void ScintillaWinUI::KeepCaretRowVisible(int oldWidth, int oldHeight)
	{
		const int height = _mainWrapper->Height();
		if (_displayViewport || _idleSuspended || !view.RetainsVisibleLayouts() ||
			!_mainWrapper->IsDrawingVisible() || !pdoc->Length() || height < vs.lineHeight) return;

		// Reject lines outside the newly clipped strip before asking for a
		// wrapped subline or checking horizontal visibility.
		const auto position = sel.CaretForDisplay();
		const auto line = pdoc->SciLineFromPosition(position.Position());
		const auto first = pcs->DisplayFromDoc(line);
		if (!pcs->GetVisible(line) || first > DisplayRowFromY(oldHeight - 1, vs.lineHeight) ||
			pcs->DisplayLastFromDoc(line) < DisplayRowFromY(height, vs.lineHeight)) return;
		const auto row = Wrapping() && pcs->GetHeight(line) > 1 ? DisplayFromPosition(position) : first;
		const double bottom = DisplayRowY(row, vs.lineHeight) + vs.lineHeight;
		// Preserve a deliberately scrolled-away caret, including partial rows.
		if (bottom <= height || bottom > oldHeight) return;
		if (!Wrapping()) {
			auto client = GetClientRectangle();
			client.right = client.left + oldWidth;
			const auto rect = vs.TextRectangle(client, BidirectionalR2L());
			// GotoPos can cause the horizontal scrollbar to appear before the
			// new caret row has painted. Query short rows directly, without
			// rebuilding the RTL canvas for the new viewport.
			const auto start = pdoc->LineStart(line);
			double x;
			if (pdoc->LineStart(line + 1) - start < 64 * 1024) {
				AutoSurface surface(this);
				if (!surface) return;
				x = view.LocationFromPosition(surface, *this, position, topLine, vs, PointEnd::start, rect).x;
			} else {
				// Don't synchronously shape a long paragraph on resize.
				const auto &visible = view.llc.VisibleLayouts();
				const auto found = visible.find(line);
				if (found == visible.end() || !found->second) return;
				const auto &layout = *found->second;
				const auto index = position.Position() - start;
				double localX = 0;
				if (layout.leadingLayout) {
					if (!layout.leadingLayout->preview || index || BidirectionalR2L()) return;
				} else {
					if (layout.validity < LineLayout::ValidLevel::positions ||
						index < 0 || index > layout.numCharsBeforeEOL) return;
					localX = layout.paragraph ?
						layout.paragraph->CaretPoint({static_cast<size_t>(index), position.TrailingEdge()}).x :
						layout.GetPosition(index);
				}
				x = localX + vs.TextStart(BidirectionalR2L()) - xOffset +
					position.VirtualSpaceWidth(vs.spaceWidth) * (BidirectionalR2L() ? -1 : 1);
			}
			if (x < rect.left || x >= rect.right) return;
		}
		ScrollToPosition(ScrollGeometry().Add({topLine, verticalOffset}, (bottom - height) / viewportScale));
	}

	void ScintillaWinUI::FocusChanged(bool focused)
	{
		if (_idleFinalized) return;
		if (!focused) CancelSmoothScroll();
		SetFocusState(focused);
	}

	void ScintillaWinUI::PointerPressed(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers)
	{
		if (_idleFinalized) return;
		CancelSmoothScroll();
		CancelReplacementRestore();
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
		if (_idleFinalized) return;
		CancelSmoothScroll();
		CancelReplacementRestore();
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
		if (_idleFinalized) return;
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
		if (_idleFinalized) return;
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

	std::optional<Sci::Line> ScintillaWinUI::VerticalWrapCandidate()
	{
		// A newly visible vertical bar narrows the XAML viewport. Avoid a
		// second full DirectWrite layout only for a measured, overflowing row.
		constexpr int longParagraph = 32 * 1024;
		if (pdoc->Length() < longParagraph || pdoc->dbcsCodePage != CpUtf8 ||
			!verticalScrollBarVisible || !horizontalScrollBarVisible || !BidirectionalEnabled() || BidirectionalR2L() ||
			!_mainWrapper->HasScrollBars()) return std::nullopt;
		const auto bars = _mainWrapper->ScrollBarVisibility();
		const auto rect = GetTextRectangle();
		if (bars.second || rect.Empty() || vs.lineHeight <= 0) return std::nullopt;
		const double pageWidth = rect.Width() * (LinesOnScreen() + 2.0);
		for (const auto &[line, ll] : view.llc.VisibleLayouts()) {
			if (!ll || ll->validity != LineLayout::ValidLevel::lines || !ll->paragraph || !ll->requiresParagraph ||
				ll->paragraphWrap != Wrap::None || ll->paragraphRightToLeft || !ll->chars ||
				ll->paragraph->Length() < longParagraph || ll->paragraph->Lines().size() != 1 ||
				ll->paragraph->WidthIncludingTrailingWhitespace() <= 4 * pageWidth ||
				line < 0 || line >= pdoc->LinesTotal() || !pcs->GetVisible(line)) continue;

			// The host can grow before the first wrap. Require a long body
			// even without hanging spaces, controls and zero-width padding.
			// Only printable ASCII contributes to the two-page width test.
			const int limit = std::min(ll->numCharsBeforeEOL, 64 * 1024);
			const auto bytes = reinterpret_cast<const unsigned char *>(ll->chars.get());
			int contentBytes = 0;
			double printed = 0;
			for (int i = 0; i < limit;) {
				const int start = i;
				const auto ch = bytes[i];
				if (UTF8IsAscii(ch)) {
					++i;
					if (ch <= ' ' || ch == 0x7f) continue;
				} else {
					const int length = UTF8Classify(bytes + i, limit - i);
					if (length & UTF8MaskInvalid) break;
					i += length;
					if (CategoriseCharacter(UnicodeFromUTF8(bytes + start)) >= ccZs) continue;
				}
				// Ignore rounding noise in the compressed position cache.
				const auto advance = ll->GetWidth(i, start);
				if (advance < 0.5) continue;
				contentBytes += i - start;
				if (UTF8IsAscii(ch)) printed += advance;
				if (contentBytes >= longParagraph && printed > 2 * pageWidth) return line;
			}
		}
		return std::nullopt;
	}

	void ScintillaWinUI::CancelWrapReservation()
	{
		if (!reservedWrapLine) return;
		reservedWrapLine.reset();
		if (_mainWrapper->HasScrollBars() && _mainWrapper->VerticalScrollBarMaximum() == 0)
			_mainWrapper->VerticalScrollBarVisible(false);
	}

	void ScintillaWinUI::RememberVisibleCaret()
	{
		// A metric change must not pull a reader back to an offscreen caret.
		// Preserve the first observation across a burst of zoom requests.
		if (_revealCaretAfterReflow || _viewportRestore || _displayViewport || _idleSuspended ||
			!_mainWrapper->IsDrawingVisible() || !pdoc->Length()) return;
		const auto rect = GetTextRectangle();
		if (rect.Empty()) return;
		const auto displayCaret = sel.CaretForDisplay();
		const auto line = pdoc->SciLineFromPosition(displayCaret.Position());
		const auto [first, end] = VisibleDisplayRows(rect, vs.lineHeight);
		if (first >= end || !pcs->GetVisible(line) || pcs->DisplayLastFromDoc(line) < first || pcs->DisplayFromDoc(line) >= end) return;
		// The start of a painted LTR preview has known geometry without
		// synchronously shaping the entire row in the old font.
		if (!BidirectionalR2L() && sel.MainCaret() == pdoc->LineStart(line) &&
			view.CanDeferLeadingLayout(*this, vs, line)) {
			// A zoom burst can invalidate the first layout before the next
			// paint. Do not shape an intermediate font to rediscover the origin.
			const bool origin = line == 0 && topLine == 0 && xOffset == 0;
			if (origin && _skipOriginReflow) return;
			const auto &visible = view.llc.VisibleLayouts();
			const auto it = visible.find(line);
			if (it != visible.end() && it->second && !it->second->paragraph &&
				(it->second->leadingLayout || (origin && it->second->validity >= LineLayout::ValidLevel::positions))) {
				_skipOriginReflow = origin;
				if (!origin && xOffset == 0 && it->second->leadingLayout && it->second->leadingLayout->preview) {
					const auto y = DisplayRowY(pcs->DisplayFromDoc(line), vs.lineHeight);
					_revealCaretAfterReflow = y >= rect.top && y + vs.lineHeight <= rect.bottom;
				}
				return;
			}
		}
		// At a bidi boundary the overtype bar follows the glyph, not the
		// insertion point. Reuse the old layout before the font changes.
		const bool overtype = inOverstrike && BidirectionalR2L() && !Wrapping() &&
			sel.Count() == 1 && sel.Empty() && !displayCaret.VirtualSpace() &&
			!posDrag.IsValid() && !HaveMouseCapture() && !pdoc->IsLineEndPosition(displayCaret.Position());
		std::shared_ptr<IParagraphLayout> paragraph;
		const auto point = LocationFromPosition(displayCaret, PointEnd::start, overtype ? &paragraph : nullptr);
		if (point.y < rect.top || point.y + vs.lineHeight > rect.bottom) return;
		if (paragraph) {
			const auto offset = static_cast<size_t>(displayCaret.Position() - pdoc->LineStart(line));
			const auto glyph = paragraph->RangeRectangles(offset, offset + pdoc->LenChar(displayCaret.Position()));
			if (!glyph.empty()) {
				const auto left = vs.TextStart(true) - xOffset + glyph.front().left;
				_revealCaretAfterReflow = left < rect.right && left + glyph.front().width > rect.left;
				return;
			}
		}
		_revealCaretAfterReflow = point.x >= rect.left && point.x < rect.right;
	}

	void ScintillaWinUI::CancelReplacementRestore() noexcept
	{
		_revealCaretAfterReflow = false;
		_skipOriginReflow = false;
		if (_viewportRestore && _viewportRestore->fromReplacement) _viewportRestore.reset();
	}

	void ScintillaWinUI::RestoreWrappedAnchor(Sci::Position anchor, double offset)
	{
		RestoreViewport(0, pdoc->SciLineFromPosition(anchor), 0, offset, true);
		if (_viewportRestore) {
			_viewportRestore->fromReplacement = true;
			_viewportRestore->replacementAnchor = anchor;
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
		_revealCaretAfterReflow = false;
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
		if (_idleFinalized) return;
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
		if (_idleFinalized) return;
		MouseLeave();
	}

	void ScintillaWinUI::HorizontalScroll(ScrollEventType event, int value) {
		if (_idleFinalized) return;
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
		if (_idleFinalized) return;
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
		if (_idleFinalized) return;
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

	void ScintillaWinUI::ResumeInlinePaint() noexcept
	{
		// Only a ready job calls this. A consumed hint owes a full redraw
		// even if a partial tile has already cleared the deferral cooldown.
		// Reissue before any TSF wait or early exit, including cancellation.
		const bool consumed = !_inlinePaintHint.exchange(false, std::memory_order_relaxed);
		if (consumed && !_idleFinalized) {
			try { Redraw(); } catch (...) { errorStatus = Status::Failure; }
		}
	}

	void ScintillaWinUI::NoteInlinePaintReload() noexcept
	{
		if (_inlinePaintState == InlinePaintState::deferred)
			_inlinePaintState = InlinePaintState::reloaded;
	}

	bool ScintillaWinUI::TryDeferInlinePaint() noexcept
	{
		// Give a ready inline edit one turn ahead of a pending full redraw.
		// Never wait here or publish from inside a surface callback.
		if (!redrawPendingText || !_inlinePaintHint.load(std::memory_order_relaxed)) return false;
		const bool reloaded = _inlinePaintState == InlinePaintState::reloaded;
		if ((!reloaded && _inlinePaintState != InlinePaintState::available) ||
			paintState != PaintState::notPainting || _readLeases != 1 || HasTextStoreLock() ||
			Wrapping() || _viewportRestore || _horizontalViewport || _displayViewport || IsScrollAnimating()) return false;

		// Invalidate only on owner resumption. Calling Invalidate here
		// can immediately queue another callback ahead of the edit.
		_inlinePaintHint.store(false, std::memory_order_relaxed);
		_inlinePaintState = reloaded ? InlinePaintState::mustPaint : InlinePaintState::deferred;
		redrawPendingText = redrawPendingMargin = false;
		NOTEPADS_EDITOR_TRACE(deferred, InlinePaintDeferred);
		return true;
	}

	IFACEMETHODIMP ScintillaWinUI::UpdatesNeeded()
	{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		::Notepads::Editor::Diagnostics::UiTrace::Scope trace{::Notepads::Editor::Diagnostics::UiTrace::Phase::UpdatesNeeded};
#endif
		try {
			if (_idleFinalized || !_mainWrapper->IsDrawingVisible()) return S_OK;
			if (TryDeferInlinePaint()) return S_OK;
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
			_skipOriginReflow = false;
			if (_viewportRestore || _displayViewport) _revealCaretAfterReflow = false;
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

			bool wrappedHeightChanged = false;
			if (_revealCaretAfterReflow) {
				// Wrap mode resets xOffset and font changes invalidate the line
				// metrics. Interior and RTL carets are positioned relative to the
				// final viewport edge. Projecting against the old scrollbar width
				// can leave them displaced even after the viewport grows.
				const auto atLineEnd = [this] {
					const auto position = sel.CaretForDisplay().Position();
					return !BidirectionalR2L() && position == pdoc->LineEnd(pdoc->SciLineFromPosition(position));
				};
				// Even an LTR line end needs final row heights when the
				// vertical bar changes the wrap width. Otherwise an idle
				// wrap between paints can move it off the reported page.
				const auto canRevealEarly = [this, &atLineEnd](const auto &bars) {
					return atLineEnd() && (!Wrapping() || bars.second == _layoutScrollBars.second);
				};
				const auto beforeWrap = _mainWrapper->ScrollBarVisibility();
				if (beforeWrap != _layoutScrollBars && !canRevealEarly(beforeWrap)) return S_OK;
				RefreshStyleData();
				wrappedHeightChanged = WrapLines(WrapScope::wsVisible, sel.CaretForDisplay());
				if (_revealCaretAfterReflow) {
					// Wrapping can itself make the vertical bar appear.
					const auto afterWrap = _mainWrapper->ScrollBarVisibility();
					_revealCaretAfterReflow = afterWrap != _layoutScrollBars;
					if (_revealCaretAfterReflow && !canRevealEarly(afterWrap)) return S_OK;
					const bool lineEndCaret = atLineEnd();
					auto policies = caretPolicies;
					const auto displayCaret = sel.CaretForDisplay();
					// Align an offscreen end to the right. Centering it would
					// overscroll half a page until the measured width clamps X.
					if (!Wrapping() && lineEndCaret)
						policies.x = { CaretPolicy::Jumps, 0 };
					SetXYScroll(XYScrollToMakeVisible(SelectionRange(displayCaret),
						XYScrollOptions::vertical | XYScrollOptions::horizontal, policies));
					CaptureHorizontalViewport();
					lastXChosen.reset();
				}
			}

			ULONG drawingBoundsCount = 0;
			winrt::check_hresult(_mainWrapper->VsisNative()->GetUpdateRectCount(&drawingBoundsCount));
			// Editor::Paint normally abandons a partial paint when wrapping
			// changes row heights. If caret preparation already did that wrap,
			// take the same full repaint path once instead of laying out and
			// drawing the new viewport separately for each compositor tile.
			// Even a single dirty tile can cover only part of the shifted rows.
			if (wrappedHeightChanged && drawingBoundsCount != 0) {
				paintState = PaintState::painting;
				paintingAllText = true;
				DrawBit(RECT{ 0, 0, _mainWrapper->Width(), _mainWrapper->Height() });
				return S_OK;
			}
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
		if (_idleFinalized) return;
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
		if (_idleFinalized) return;
		if (row < 0 || !std::isfinite(offset) || offset < 0) throw winrt::hresult_invalid_argument();
		CancelSmoothScroll();
		if (!BeginScrollInteraction()) return;
		RefreshStyleData();
		ScrollToPosition({static_cast<Sci::Line>(std::min<int64_t>(row, std::numeric_limits<Sci::Line>::max())), offset});
		NotifyUpdateUI();
	}

	void ScintillaWinUI::SetDisplayViewport(int64_t row, double leadingOffset, double offset)
	{
		if (_idleFinalized) return;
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
			// Resolve a replacement anchor in the already required layout.
			// A second lookup can allocate another copy of an uncached long line.
			if (request.replacementAnchor >= 0) {
				std::shared_ptr<LineLayout> wrapped;
				WrapOneLine(surface, line, &wrapped);
				if (wrapped)
					subLine = wrapped->SubLineFromPosition(static_cast<int>(request.replacementAnchor - pdoc->LineStart(line)), PointEnd::start);
			} else {
				WrapOneLine(surface, line);
			}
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
		const bool clampReplacement = request.fromReplacement && trackLineWidth &&
			!Wrapping() && !BidirectionalR2L() && request.horizontalOffset > 0;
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
			// Retrying after a scrollbar layout can leave the provisional
			// extent from an earlier preview larger than the final measurement.
			if (clampReplacement && !view.HasPendingLeadingLayouts())
				scrollWidth = std::max({1, measured, view.lineWidthMaxSeen});
			else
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
					// For indexed plain rows the loader has already checked the
					// entire row. Byte zero is at the left edge, even if no worker
					// has run yet. Other rows still need verified geometry.
					confirmedLeadingCaret = pending->preview || (job && job->PreviewReady()) ||
						(!BidirectionalR2L() && !pdoc->HasStyleStorage() && reprs->OnlyDefaultUtf8() &&
							pdoc->IsPlainPreviewLine(0));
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
				if (!confirmedLeadingCaret) {
					const SelectionRange caretRange(sel.CaretForDisplay());
					auto options = XYScrollOptions::horizontal;
					// At a bidi boundary the overtype glyph can be far from the insertion point.
					if (BidirectionalR2L() && !caretRange.caret.VirtualSpace())
						options = options | XYScrollOptions::revealShortRow;
					x = XYScrollToMakeVisible(caretRange, options, caretPolicies).xOffset;
				}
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
		// A replacement can remove the entire horizontal extent. A prefix
		// preview is not proof of a shorter row: defer that clamp to the
		// existing width reconciliation after the full layout arrives.
		const bool deferClamp = clampReplacement && view.HasPendingLeadingLayouts();
		if (clampReplacement && !deferClamp) {
			// Use the same inclusive maximum as the deferred metrics pass.
			const auto range = GetHorizontalScrollRange();
			x = std::min(x, std::max(0, range.documentWidth - std::max(1, range.pageWidth) + 1));
		}
		// Independent session restores retain their absolute LTR position.
		if (trackLineWidth && !Wrapping() && (request.documentLine < 0 || !BidirectionalR2L())) {
			if (x > 0) scrollWidth = std::max(scrollWidth, x + GetHorizontalScrollRange().pageWidth);
		}
		// This explicit saved offset supersedes the pre-load font/DPI width
		// measurement, including while awaiting scrollbar layout.
		pendingWidthMeasure = deferClamp ? WidthMeasure::metrics : WidthMeasure::none;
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
		HRESULT beginDrawHR;
		{
			NOTEPADS_EDITOR_TRACE(beginTile, SurfaceBegin);
			beginDrawHR = sisNativeWithD2D->BeginDraw(drawingBounds, __uuidof(::IDXGISurface), surface.put_void(), &surfaceOffset);
		}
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
			{
				NOTEPADS_EDITOR_TRACE(paintTile, SurfacePaint);
				Paint(surf.get(), rcPaint);
			}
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

		HRESULT result;
		{
			NOTEPADS_EDITOR_TRACE(finishTile, SurfaceFinish);
			result = draw.Finish();
		}
		if (deviceLost(result))
		{
			_mainWrapper->CreateGraphicsDevices(true);
			InvalidateStyleRedraw();
			return;
		}
		winrt::check_hresult(result);
		_inlinePaintState = InlinePaintState::available;
	}

	// A scalar boundary inside a joined emoji or base + mark can have the
	// same X as the previous caret. Move by extended grapheme on the logical
	// path; visual paragraph movement still uses DirectWrite's hit tests.
	Sci::Position ScintillaWinUI::CharacterStep(Sci::Position position, int direction) const noexcept
	{
		const auto length = pdoc->Length();
		if (!IsUnicodeMode() || length > INT32_MAX || position < 0 || position > length ||
			(position == 0 && direction < 0) || (position == length && direction > 0))
			return direction;
		const auto next = pdoc->NextPosition(position, direction);
		if (next <= 0 || next >= length) return direction;
		const auto before = static_cast<unsigned char>(pdoc->CharAt(next - 1));
		const auto after = static_cast<unsigned char>(pdoc->CharAt(next));
		// Keep the normal ASCII, control and CRLF handling in Scintilla.
		if ((before < 0x80 && after < 0x80) || before < 0x20 || after < 0x20) return direction;

		// Borrow both sides of the gap only for this call. The ICU provider
		// decodes small windows and reports native UTF-8 byte positions.
		const auto gap = pdoc->GapPosition();
		::WinUIEditor::SplitText source{
			{pdoc->RangePointer(0, gap), static_cast<size_t>(gap)},
			{pdoc->RangePointer(gap, length - gap), static_cast<size_t>(length - gap)}
		};
		// A different view may reenter navigation before this view has
		// received its change notification. Never reuse or populate the
		// prefix during an edit or document attachment.
		auto *run = pdoc->ModificationInProgress() || pdoc->InAtomicReplacement() ||
			_committingDocumentPointer ? nullptr : &_regionalRun;
		const auto edges = ::WinUIEditor::GraphemeAt(source, static_cast<int32_t>(position), direction, run);
		const auto boundary = direction > 0 ? edges.end : edges.start;
		return boundary < 0 ? direction : boundary - position;
	}

	Sci::Position ScintillaWinUI::AutomationCharacterBoundary(Sci::Position position, int direction) const noexcept
	{
		return pdoc->MovePositionOutsideChar(std::clamp(position, Sci::Position{0}, pdoc->Length()), direction, false);
	}

	std::wstring ScintillaWinUI::AutomationText(Sci::Position start, Sci::Position end) const
	{
		start = AutomationCharacterBoundary(start, 1);
		end = std::max(start, AutomationCharacterBoundary(end, -1));
		std::wstring result;
		std::array<char, 8192> bytes{};
		while (start < end)
		{
			const auto boundary = AutomationCharacterBoundary(start + std::min<Sci::Position>(end - start, bytes.size()), -1);
			const auto count = boundary - start;
			pdoc->GetCharRange(bytes.data(), start, count);
			const auto text = std::string_view(bytes.data(), static_cast<size_t>(count));
			if (IsUnicodeMode()) TextStoreConversions::AppendUtf16(text, result);
			else result += DecodeDocumentText(text);
			start = boundary;
		}
		return result;
	}

	std::wstring ScintillaWinUI::DecodeDocumentText(std::string_view text) const
	{
		// Style charsets choose the byte decoder, while SCI_SETCODEPAGE chooses
		// character boundaries. Code page zero remains one byte per character
		// even if its font uses a DBCS charset.
		std::wstring result(TextStoreConversions::CountDocumentUnits(pdoc->dbcsCodePage, text), L'\0');
		if (!TextStoreConversions::WriteDocumentUtf16(CodePageOfDocument(), pdoc->dbcsCodePage, text, result.data())) winrt::throw_hresult(E_FAIL);
		return result;
	}

	UINT ScintillaWinUI::CodePageOfDocument() const noexcept {
		// An explicit multibyte code page also defines Document's character
		// boundaries; a style charset must not select a different decoder.
		if (pdoc->dbcsCodePage) return pdoc->dbcsCodePage;
		return CodePageFromCharSet(vs.styles[StyleDefault].characterSet, pdoc->dbcsCodePage);
	}

	sptr_t ScintillaWinUI::GetTextLength() {
		return DocPositionToAcp(pdoc->Length());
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
		if (wParam > static_cast<uptr_t>((std::numeric_limits<Sci::Position>::max)())) winrt::throw_hresult(E_INVALIDARG);
		const Sci::Position lengthWanted = wParam - 1;
		auto end = pdoc->GetRelativePositionUTF16(0, lengthWanted);
		if (end < 0) end = pdoc->Length();
		const auto text = AutomationText(0, end);
		if (text.size() > static_cast<size_t>(lengthWanted)) winrt::throw_hresult(E_FAIL);
		std::copy(text.begin(), text.end(), ptr);
		ptr[text.size()] = L'\0';
		return text.size();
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
		if (_idleFinalized) return;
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
			const auto source = _dragSource;
			const auto revision = _documentRevision;
			const auto generation = _dragGeneration;
			if (source && !DragSourceCurrent(*source)) co_return Operation::None;
			const auto text = co_await dataView.GetTextAsync();
			// Reject target edits while data is pending and recheck the drag source.
			if (text.empty() || !CanMutateForDrag() || _dragGeneration != generation ||
				_documentRevision != revision || source != _dragSource || (source && !DragSourceCurrent(*source)))
			{
				co_return Operation::None;
			}
			if (source) {
				// Both Move and Ctrl+drag use the original counted bytes.
				DropAt(movePos, source->text, operation == Operation::Move, false);
			} else {
				const auto encoded = EncodeWString(std::wstring_view(text));
				DropAt(movePos, encoded, operation == Operation::Move, false);
			}
			// A rejected insertion must not authorize deletion in another editor.
			if (_documentRevision == revision) co_return Operation::None;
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

	void ScintillaWinUI::CaptureDragSource()
	{
		auto text = SelectionRangeText();
		const bool hasNul = text.find('\0') != std::string::npos;
		_dragSource = std::make_shared<DragSource>(DragSource{
			_documentRevision, _documentAttachmentGeneration, _dragGeneration, sel.selType,
			sel.Main(), sel.RectangularCopy(), sel.RangesCopy(), std::move(text), hasNul });
		inDragDrop = DragDrop::dragging;
		dropWentOutside = true;
	}

	bool ScintillaWinUI::DragSourceCurrent(const DragSource &source) const noexcept
	{
		// Drag caret repaint changes SelectionRevision. Rectangle serialization
		// records only the corners, so compare every actual deletion range.
		if (inDragDrop != DragDrop::dragging || _dragSource.get() != &source ||
			source.revision != _documentRevision || source.attachment != _documentAttachmentGeneration ||
			source.generation != _dragGeneration || source.shape != sel.selType ||
			source.main != sel.Main() || source.ranges.size() != sel.Count() ||
			(sel.IsRectangular() && !(source.corners == sel.RectangularCopy()))) return false;
		for (size_t i = 0; i < source.ranges.size(); ++i)
			if (!(source.ranges[i] == sel.Range(i))) return false;
		return true;
	}

	void ScintillaWinUI::CompleteExternalMove(const DragSource &source)
	{
		// Other editors only receive public text. A Move receipt for that
		// lossy representation cannot authorize deletion of the original.
		if (dropWentOutside && !source.hasNul && CanMutateForDrag() && DragSourceCurrent(source))
			ClearSelection();
	}

	winrt::fire_and_forget ScintillaWinUI::DoDragAsync()
	{
		auto lifetime = get_strong();
		if (!_dragPointer || _dragSource) co_return;
		try
		{
			CaptureDragSource();
			const auto source = _dragSource;
			const auto operation{ co_await _mainWrapper->StartDragAsync(_dragPointer) };
			if (operation == winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation::Move)
				CompleteExternalMove(*source);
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
		_dragSource.reset();
		if (!_idleFinalized) SetDragPosition(SelectionPosition(Sci::invalidPosition));
	}

	winrt::hstring ScintillaWinUI::GetDragData() const
	{
		if (!_dragSource) return {};
		if (!_dragSource->hasNul) return winrt::to_hstring(std::string_view(_dragSource->text));
		auto text = _dragSource->text;
		std::replace(text.begin(), text.end(), '\0', ' ');
		return winrt::to_hstring(std::string_view(text));
	}

	void ScintillaWinUI::ListNotify(ListBoxEvent *event)
	{
		// The popup child owns only its wrapper. A client notification can drop
		// the editor owner before the base completion continues after NotifyParent.
		auto lifetime = get_strong();
		if (_idleFinalized) return;
		ScintillaBase::ListNotify(event);
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (event->event == ListBoxEvent::EventType::doubleClick && DiagnosticListNotifyCompletion)
			DiagnosticListNotifyCompletion(_idleFinalized, ac.Active(), _documentRevision);
#endif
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
	sptr_t ScintillaWinUI::OnSetDocPointer(uptr_t /*wParam*/, sptr_t lParam)
	{
		const auto lifetime = get_strong();
		auto document = static_cast<Document *>(static_cast<IDocumentEditable *>(PtrFromSPtr(lParam)));
		auto releasePrevious = [](Document *value) { value->Release(); };
		if (document) document->AddRef();
		std::unique_ptr<Document, decltype(releasePrevious)> requestedDocument(document, releasePrevious);
		// A previously obtained pointer can name a document now being read
		// or notifying its watchers. Recheck both sides after host callbacks.
		const auto checkAttachment = [&]() {
			CheckDocumentChange();
			if (document && (document->ReadLeaseCount() || document->ModificationInProgress() || document->InAtomicReplacement()))
				winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		};
		checkAttachment();
		if (document == pdoc) return 0;
		if (_settingDocumentPointer || _journal) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		_settingDocumentPointer = true;
		struct ResetAttachment { ScintillaWinUI &view; ~ResetAttachment() noexcept {
			view._committingDocumentPointer = view._settingDocumentPointer = false;
		} } reset{*this};
		++_documentAttachmentGeneration;
		_scrollSelection.reset();
		// Both calls publish synchronous host events. Nested attachment changes
		// are rejected, while ordinary cancellation event ordering is preserved.
		FinishCoreTextComposition();
		if (!_idleFinalized) CancelModes();
		checkAttachment();
		if (_journal) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (document == pdoc) return 0;
		const auto oldLen{ DocPositionToAcp(pdoc->Length()) };
		auto previous = pdoc;
		previous->AddRef();
		std::unique_ptr<Document, decltype(releasePrevious)> previousOwner(previous, releasePrevious);
		// Prepare the default document and its ACP index before the base setter
		// can publish it. This reference also owns it if preparation fails.
		std::unique_ptr<Document, decltype(releasePrevious)> createdDocument(nullptr, releasePrevious);
		if (!document)
		{
			auto created = std::make_unique<Document>(DocumentOption::Default);
			created->AddRef();
			document = created.release();
			createdDocument.reset(document);
		}
		document->AllocateLineCharacterIndex(LineCharacterIndexType::Utf16);
		const auto reconcile = [&]() noexcept
		{
			previous->ReleaseLineCharacterIndex(LineCharacterIndexType::Utf16);
			_redrawPendingLeadingLayouts = false;
			_viewportRestore.reset();
			_displayViewport.reset();
			_horizontalViewport.reset();
			_syntaxState.reset();
			_syntaxMemoryPaused = false;
			++_documentRevision;
			NoteInlinePaintReload();
			_documentSequence = 0;
			if (!pdoc->IsCollectingUndo()) pdoc->SetUndoCollection(true);
		};
		_committingDocumentPointer = true;
		constexpr sptr_t ret = 0;
		try
		{
			// CancelModes already completed before index acquisition.
			_regionalRun = {};
			Editor::SetDocPointer(document);
		}
		catch (...)
		{
			// SetScrollBars can fail after the base setter has committed pdoc.
			// Retire the detached document's state before propagating that error.
			if (pdoc == document) reconcile();
			else document->ReleaseLineCharacterIndex(LineCharacterIndexType::Utf16);
			throw;
		}
		reconcile();
		_committingDocumentPointer = _settingDocumentPointer = false;
		if (_idleFinalized) winrt::throw_hresult(RO_E_CLOSED);
		const auto attachment = _documentAttachmentGeneration;
		const auto newLen{ DocPositionToAcp(pdoc->Length()) };
		TS_TEXTCHANGE chg{};
		chg.acpStart = 0;
		if (!TextStoreConversions::TryAcp(oldLen, chg.acpOldEnd) ||
			!TextStoreConversions::TryAcp(newLen, chg.acpNewEnd)) return ret;
		if (_tsfCore)
		{
			const auto context = _editContext;
			context.NotifyTextChanged(winrt::Windows::UI::Text::Core::CoreTextRange{ chg.acpStart, chg.acpOldEnd }, chg.acpNewEnd - chg.acpStart, winrt::Windows::UI::Text::Core::CoreTextRange{ static_cast<int32_t>(DocPositionToAcp(SelectionStart().Position())), static_cast<int32_t>(DocPositionToAcp(SelectionEnd().Position())) });
		}
		else if (const auto sink = _tfTextStoreACPSink; sink && _lock == NONE)
		{
			const auto sinkGeneration = _textStoreSinkGeneration;
			if (_textStoreSinkMask & TS_AS_TEXT_CHANGE) sink->OnTextChange(0, &chg);
			if (!_idleFinalized && pdoc == document && attachment == _documentAttachmentGeneration &&
				sink == _tfTextStoreACPSink && sinkGeneration == _textStoreSinkGeneration && (_textStoreSinkMask & TS_AS_SEL_CHANGE))
				sink->OnSelectionChange();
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
		case Message::SetSel:
		case Message::SetEmptySelection:
		case Message::SetSelectionStart:
		case Message::SetSelectionEnd:
		case Message::SetCurrentPos:
		case Message::SetAnchor:
			// A replacement's deferred first paint must not undo navigation
			// issued after publication. Preserve independent session restores.
			CancelReplacementRestore();
			[[fallthrough]];
		case Message::SetDocPointer:
		case Message::SetZoom:
		case Message::ZoomIn:
		case Message::ZoomOut:
		case Message::SetWrapMode:
		case Message::SetBidirectional:
		case Message::StyleSetSize:
		case Message::StyleSetSizeFractional:
		case Message::StyleSetFont:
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
		// Inline rollback journals only the removed bytes. Keep callbacks
		// from restyling retained bytes in the transient document.
		if (pdoc->PublishingEdits() && !pdoc->StyleStorageIsOptional() &&
			(iMessage == Message::AddStyledText || iMessage == Message::StartStyling || iMessage == Message::SetStyling ||
			 iMessage == Message::SetStylingEx || iMessage == Message::ClearDocumentStyle))
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (iMessage == Message::SetILexer)
		{
			RequireLexerChange();
			// Prepare all allocating state before adopting the caller's lexer.
			DocumentLexState();
			auto lex = pdoc->GetLexInterface();
			if (lParam) pdoc->SetStyleStorage(true, false);
			if (_syntaxState || _syntaxMemoryPaused) {
				idleStyling = IdleStyling::None;
				needIdleStyling = false;
			}
			_syntaxState.reset();
			_syntaxMemoryPaused = false;
			// Ownership transfer is last and noexcept, as in Scintilla's raw API.
			lex->SetInstance(static_cast<ILexer5 *>(PtrFromSPtr(lParam)));
			return 0;
		}
		const bool leased = pdoc->ReadLeaseCount() != 0;
		if (leased || modifying)
		{
			if (iMessage == Message::SetReadOnly ||
				iMessage == Message::SetDocPointer || iMessage == Message::GetDocPointer ||
				iMessage == Message::GetCharacterPointer || iMessage == Message::GetRangePointer ||
				iMessage == Message::Allocate || iMessage == Message::AllocateLines ||
				iMessage == Message::AllocateLineCharacterIndex || iMessage == Message::ReleaseLineCharacterIndex ||
				// A leased literal replacement also reads the word classification tables.
				(leased && (iMessage == Message::SetChangeHistory || iMessage == Message::SetLineEndTypesAllowed ||
					iMessage == Message::SetWordChars || iMessage == Message::SetWhitespaceChars ||
					iMessage == Message::SetPunctuationChars || iMessage == Message::SetCharsDefault ||
					iMessage == Message::SetCharacterCategoryOptimization)) ||
				iMessage == Message::SetCodePage)
				winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		}
		if (_journal && iMessage == Message::SetCodePage && wParam != CpUtf8)
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (_journal && (iMessage == Message::SetEOLMode || iMessage == Message::ConvertEOLs) &&
			wParam != static_cast<uptr_t>(EndOfLine::Cr)) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (atomicReplacement || leased)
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
			case Message::AddUndoAction:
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
#if defined(_DEBUG) || defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		case Message::PrivateLexerCall:
		{
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (wParam == 0x4e500007) return ProbeTextStoreRead(lParam);
			if (wParam == 0x4e500008) return ProbeTextStoreLock();
			if (wParam == 0x4e500009) return ProbeTextStoreBoundaries();
			if (wParam == 0x4e50000a) return ProbeTextStoreDeferred(lParam);
			if (wParam == 0x4e500011 || wParam == 0x4e500012) {
				// Hold or double-click at the same point on the first row.
				if (HaveMouseCapture()) return 0;
				const Point pt{ static_cast<float>(lParam), vs.lineHeight / 2.0f };
				_probeSelectionCapture = true;
				ButtonDownWithModifiers(pt, lastClickTime + 5000, KeyMod::Norm);
				const auto pressed = sel.MainCaret();
				if (wParam == 0x4e500011) {
					for (int tick = 0; tick < 3; tick++)
						TickFor(TickReason::scroll);
					ButtonUpWithModifiers(pt, lastClickTime + 300, KeyMod::Norm);
					return !HaveMouseCapture() && sel.MainCaret() == pressed && sel.Empty();
				}
				ButtonUpWithModifiers(pt, lastClickTime + 60, KeyMod::Norm);
				_probeSelectionCapture = true;
				ButtonDownWithModifiers(pt, lastClickTime + 90, KeyMod::Norm);
				const auto word = sel.RangeMain();
				for (int tick = 0; tick < 5; tick++)
					TickFor(TickReason::scroll);
				ButtonUpWithModifiers(pt, lastClickTime + 500, KeyMod::Norm);
				return !HaveMouseCapture() && sel.RangeMain() == word;
			}
			if (wParam == 0x4e50000e)
			{
				if (lParam == 23) {
					// Exercise direct overtype without sending physical keystrokes.
					InsertCharacter("X", Scintilla::CharacterSource::DirectInput);
					return 1;
				}
				if (lParam == 2) return ProbeNativeAdmissions();
				if (lParam == 3) return ProbeTextStoreGeometry();
				if (lParam == 4) return ProbeTextStoreOutputs();
				if (lParam >= 5 && lParam <= 13) return ProbeTextStorePostReview(lParam);
				if (lParam == 21 || lParam == 22) {
					// Arm a one-shot observer failure, or disarm and report
					// whether the failure was consumed by a publication.
					return !std::exchange(_failReplacementAfterDelete, lParam == 21);
				}
				if (lParam == 20) {
					// Exercise eligibility without asking the compositor for
					// tiles outside its callback when a deferral is denied.
					if (_readLeases || _inlinePaintHint) return 0;
					Redraw();
					AcquireReadLease();
					_inlinePaintHint = true;
					const bool skipped = TryDeferInlinePaint();
					ResumeInlinePaint();
					ReleaseReadLease();
					return redrawPendingText ? (skipped ? 1 : 2) : 0;
				}
				if (lParam == 14) {
					// Simulate a completed partial tile between a deferred full
					// redraw and cancellation on the owner, without publishing.
					if (_readLeases || _inlinePaintState != InlinePaintState::available || _inlinePaintHint) return 0;
					Redraw();
					AcquireReadLease();
					_inlinePaintHint = true;
					const bool skipped = SUCCEEDED(UpdatesNeeded()) &&
						_inlinePaintState == InlinePaintState::deferred && !redrawPendingText;
					_inlinePaintState = InlinePaintState::available;
					ResumeInlinePaint();
					ReleaseReadLease();
					return skipped && redrawPendingText;
				}
				if (lParam == 15 || lParam == 16 || lParam == 18 || lParam == 19) {
					// Simulate pointer capture without an OS pointer. Keep the
					// actual selection, replacement and move/up paths intact.
					if (HaveMouseCapture() || sel.Empty()) return 0;
					_probeSelectionCapture = true;
					selectionGestureRetired = false;
					selectionUnit = lParam == 15 ? TextUnit::word : lParam == 16 ? TextUnit::wholeLine : TextUnit::character;
					inDragDrop = lParam == 18 ? DragDrop::initial : DragDrop::none;
					originalAnchorPos = wordSelectAnchorStartPos = lineAnchorPos = sel.RangeMain().Start().Position();
					wordSelectAnchorEndPos = sel.RangeMain().End().Position();
					wordSelectInitialCaretPos = -1;
					if (lParam == 19) hotSpotClickPos = originalAnchorPos;
					return 1;
				}
				if (lParam == 17) {
					if (!_probeSelectionCapture || inDragDrop != DragDrop::none) return 0;
					const bool retired = selectionGestureRetired && hotSpotClickPos == Sci::invalidPosition;
					const auto ranges = sel.RangesCopy();
					autoScrollTimer.ticksToWait = 0;
					ButtonMoveWithModifiers(Point{ 120, 32 }, 1000, KeyMod::Norm);
					ButtonUpWithModifiers(Point{ 120, 32 }, 1010, KeyMod::Norm);
					return retired && !HaveMouseCapture() && sel.RangesCopy() == ranges;
				}
				if ((lParam >= 24 && lParam <= 31) || (lParam >= 100 && lParam <= 107))
				{
					if (_transferProbeOperation && _transferProbeOperation.Status() == winrt::Windows::Foundation::AsyncStatus::Started)
						winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
					_transferProbeOperation = lParam < 100 ? ProbeDragAsync(lParam) : ProbePasteContentAsync(lParam - 100);
					return 1;
				}
				if (lParam == 200)
				{
					if (!_transferProbeOperation) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
					if (_transferProbeOperation.Status() == winrt::Windows::Foundation::AsyncStatus::Started) return 0;
					auto operation = std::exchange(_transferProbeOperation, nullptr);
					operation.GetResults();
					return 1;
				}
				return ProbeRetiredTextServices(lParam);
			}
#endif
#ifdef _DEBUG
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
#endif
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
			const auto attachment = _documentAttachmentGeneration;
			if (FinishCoreTextComposition())
			{
				CheckDocumentChange();
				if (attachment != _documentAttachmentGeneration) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
			}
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
			_skipOriginReflow = false;
			_revealCaretAfterReflow = false;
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
			CancelReplacementRestore();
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

		case Message::LinesJoin:
			// A sparse join may remove thousands of separators. Keep each
			// document event for the journal, but avoid asking the input
			// service to remeasure the growing paragraph at every step.
			if (_shouldNotifyTsf && !_textInputNotification && _lock == NONE && IsUnicodeMode() &&
				(_tsfCore || (_tfTextStoreACPSink && (_textStoreSinkMask & TS_AS_TEXT_CHANGE))) &&
				targetRange.start.Position() >= 0 && targetRange.end.Position() <= pdoc->Length() &&
				targetRange.end.Position() > targetRange.start.Position() &&
				targetRange.end.Position() - targetRange.start.Position() > 64 * 1024 &&
				pdoc->SciLineFromPosition(targetRange.end.Position()) -
					pdoc->SciLineFromPosition(targetRange.start.Position()) > 4) {
				TextInputNotification notification(*this);
				notification.RunBatch([this] { LinesJoin(); });
				return 0;
			}
			return __super::WndProc(iMessage, wParam, lParam);

		case Message::StyleSetSizeFractional:
			if (wParam == StyleDefault && vs.styles[StyleDefault].size != lParam) {
				RememberVisibleCaret();
				// A zoom-out can also invalidate the pre-wrap overflow estimate.
				if (lParam < vs.styles[StyleDefault].size) CancelWrapReservation();
			}
			return __super::WndProc(iMessage, wParam, lParam);

		case Message::SetWrapMode: {
			if (wParam != static_cast<uptr_t>(vs.wrap.state)) RememberVisibleCaret();
			const auto revision = _documentRevision;
			const auto candidate = !Wrapping() && wParam == static_cast<uptr_t>(Wrap::Word) ?
				VerticalWrapCandidate() : std::nullopt;
			if (wParam != static_cast<uptr_t>(Wrap::None)) {
				_displayViewport.reset();
				_horizontalViewport.reset();
			} else if (Wrapping() && BidirectionalR2L() && !_viewportRestore && !_displayViewport) {
				// Wrapped rows have no horizontal pan. Start the unwrapped canvas
				// at its leading edge once the new measurements are available.
				_horizontalViewport = { 0, _mainWrapper->LogicalDpi() / 96.0, 0 };
			}
			const auto result = __super::WndProc(iMessage, wParam, lParam);
			if (vs.wrap.state != Wrap::Word) CancelWrapReservation();
			if (candidate && revision == _documentRevision && vs.wrap.state == Wrap::Word && wrapPending.NeedsWrap()) {
				// Reserve only space. Range and thumb still come from real rows.
				reservedWrapLine = candidate;
				_deferWrapIdle = true;
				_mainWrapper->VerticalScrollBarVisible(true);
			}
			return result;
		}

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
				const auto attachment = _documentAttachmentGeneration;
				if (FinishCoreTextComposition())
				{
					CheckDocumentChange();
					if (attachment != _documentAttachmentGeneration) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
				}
				_horizontalViewport.reset();
				const auto revision = _documentRevision;
				const auto result = __super::WndProc(iMessage, wParam, lParam);
				if (revision != _documentRevision && !pdoc->IsCollectingUndo()) NoteInlinePaintReload();
				return result;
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

	void ScintillaWinUI::CheckDocumentChange() const
	{
		if (_idleFinalized) winrt::throw_hresult(RO_E_CLOSED);
		if (pdoc->ReadLeaseCount() || pdoc->ModificationInProgress() || pdoc->InAtomicReplacement())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
	}

	std::shared_ptr<const void> ScintillaWinUI::AcquireLexerChangeLease()
	{
		auto policy = pdoc->HoldLexerPolicy();
		_lexerChangeLeases.fetch_add(1, std::memory_order_relaxed);
		return policy;
	}

	void ScintillaWinUI::RequireLexerChange() const
	{
		if (_idleFinalized) winrt::throw_hresult(RO_E_CLOSED);
		// Ordinary readers freeze bytes/undo, not optional UI-thread coloring.
		// Regex publication additionally captures the document's style policy.
		if (_committingDocumentPointer || _lexerChangeLeases || pdoc->LexerPolicyHeld() || pdoc->ModificationInProgress() || pdoc->InAtomicReplacement())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
	}

	void ScintillaWinUI::AcquireReadLease()
	{
		if (_committingDocumentPointer || pdoc->ModificationInProgress() || pdoc->UndoSequenceDepth() != 0 || pdoc->TentativeActive())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		pdoc->SetReadLease(true);
		if (_readLeases.fetch_add(1, std::memory_order_relaxed) == 0)
			_hiddenLeaseAnchor = Sci::invalidPosition;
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
		state.readOnly = pdoc->ConfiguredReadOnly();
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

	std::vector<Range> ScintillaWinUI::AutomationVisibleLineRanges() {
		const auto [first, end] = AutomationVisibleDisplayRows();
		std::vector<Range> ranges;
		// The viewport bounds both allocation and traversal, even if a single
		// folded interval contains millions of physical document lines.
		ranges.reserve(static_cast<size_t>(end - first));
		for (auto display = first; display < end;) {
			if (pcs->IsDisplayGap(display)) { ++display; continue; }
			const auto line = pcs->DocFromDisplay(display);
			display = std::max(display + 1, pcs->DisplayLastFromDoc(line) + 1);
			ranges.emplace_back(pdoc->LineStart(line), pdoc->LineEnd(line));
		}
		return ranges;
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
			const Sci::Position lineStart = pdoc->LineStart(line);
			const XYPOSITION originX = vs.TextStart(BidirectionalR2L()) - xOffset;
			const XYPOSITION originY = DisplayRowY(pcs->DisplayFromDoc(line), vs.lineHeight);
			// TSF can query the caret synchronously while publishing an edit.
			// A single-byte UTF-8 line has no directional runs. Its unwrapped
			// LTR origin is exact without promoting a pending multi-MiB layout.
			if (start == end && start == lineStart && !Wrapping() && !BidirectionalR2L() &&
				wrapWidth == LineLayout::wrapWidthInfinite && pdoc->dbcsCodePage == CpUtf8 &&
				FlagSet(pdoc->LineCharacterIndex(), LineCharacterIndexType::Utf16)) {
				const auto bytes = pdoc->LineStart(line + 1) - lineStart;
				if (bytes >= 64 * 1024 && bytes == pdoc->IndexLineStart(line + 1, LineCharacterIndexType::Utf16) -
					pdoc->IndexLineStart(line, LineCharacterIndexType::Utf16)) {
					appendCaret(Point{originX, originY});
					continue;
				}
			}
			const auto ll = view.RetrieveLineLayout(line, *this);
			if (!ll) { markClipped(); continue; }
			view.LayoutLine(*this, surface, vs, ll.get(), wrapWidth);
			const auto localStart = static_cast<int>(std::clamp<Sci::Position>(start - lineStart, 0, ll->numCharsBeforeEOL));
			const auto localEnd = static_cast<int>(std::clamp<Sci::Position>(end - lineStart, 0, ll->numCharsBeforeEOL));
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
		if (encoded.empty() || DecodeDocumentText(encoded) != text) return Range(-1, -1);
		if (encoded.size() > static_cast<size_t>(std::numeric_limits<Sci::Position>::max()))
			winrt::throw_hresult(E_INVALIDARG);
		auto length = static_cast<Sci::Position>(encoded.size());
		if (!pdoc->HasCaseFolder()) pdoc->SetCaseFolder(CaseFolderForEncoding());
		const auto position = pdoc->FindText(backward ? end : start, backward ? start : end,
			encoded.data(), ignoreCase ? FindOption::None : FindOption::MatchCase, &length);
		return position < 0 ? Range(-1, -1) : Range(position, position + length);
	}

	std::pair<Range, Sci::Position> ScintillaWinUI::FindLiteralSlice(Sci::Position start,
		const LiteralPattern &pattern, Sci::Position reverseOrigin, bool singleSlice, LiteralSearch *stream) {
		NOTEPADS_EDITOR_TRACE(slice, SearchSlice);
		CaseFolderUnicode folder;
		const auto until = std::chrono::steady_clock::now() + std::chrono::milliseconds(6);
		const bool previous = reverseOrigin >= 0;
		const auto end = previous ? 0 : pdoc->LengthNoExcept();
		auto cursor = start;
		do {
			Sci::Position length{};
			const auto [found, next] = stream ? stream->Next(*pdoc, cursor, reverseOrigin, length, folder) :
				pdoc->FindLiteralSlice(cursor, reverseOrigin, pattern, length, folder, previous);
			if (found >= 0) return {Range(found, found + length), next};
			cursor = next;
		} while (!singleSlice && cursor != end && std::abs(cursor - start) < 512 * 1024 && std::chrono::steady_clock::now() < until);
		return {Range(-1, -1), cursor};
	}

	std::wstring ScintillaWinUI::GetSearchWord(Sci::Position maxBytes) const {
		if (maxBytes <= 0) return {};
		const auto caret = sel.MainCaret();
		const auto start = pdoc->ExtendWordSelect(caret, -1, true, maxBytes);
		if (caret - start > maxBytes) return {};
		const auto end = pdoc->ExtendWordSelect(caret, 1, true, maxBytes - (caret - start));
		if (end - start > maxBytes) return {};
		return AutomationText(start, end);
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
		const bool changeEol = pdoc->eolMode != EndOfLine::Cr;
		if (_committingDocumentPointer || !file || pdoc->dbcsCodePage != CpUtf8 || (rotate ? !_journal || DocumentSequence() != sequence : static_cast<bool>(_journal)) ||
			pdoc->ModificationInProgress() || pdoc->UndoSequenceDepth() != 0 || (changeEol && _readLeases)) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		_retiringJournals.erase(std::remove_if(_retiringJournals.begin(), _retiringJournals.end(),
			[](auto const &value) { return value->IsStopped(); }), _retiringJournals.end());
		// Reserve the prior writer and one future Stop before publication.
		_retiringJournals.reserve(_retiringJournals.size() + 2);
		if (_journal && _journal->PreparingReplacement()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		auto next = std::make_shared<WinUIEditor::NativeDocumentJournal>(*pdoc, std::move(file), sequence);
		if (_journal) _retiringJournals.push_back(_journal->File());
		_journal = std::move(next);
		if (changeEol) pdoc->eolMode = EndOfLine::Cr;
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
		if (leases) pdoc->SetReadLease(false);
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
		if (_readLeases != 1 || pdoc->ReadLeaseCount() != 1) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (_journal) _journal->BeginReplacement();
		return _journal;
	}

	void ScintillaWinUI::CaptureReplacementViewport(ReplacementBounds &bounds) const noexcept
	{
		bounds.originalTop = TopDocumentPosition(bounds);
		bounds.originalSubLine = topLine - pcs->DisplayFromDoc(pcs->DocFromDisplay(topLine));
	}

	Sci::Position ScintillaWinUI::TopDocumentPosition(const ReplacementBounds &bounds) const noexcept
	{
		if (_viewportRestore && _viewportRestore->replacementAnchor >= 0)
			return _viewportRestore->replacementAnchor;
		const auto line = pcs->DocFromDisplay(topLine);
		const auto start = pdoc->LineStart(line);
		if (!Wrapping()) return start;
		const auto sub = topLine - pcs->DisplayFromDoc(line);
		if (sub <= 0) return start;
		// Only trust a row already laid out for this viewport. Never measure
		// an unpainted paragraph synchronously while taking the read lease.
		const auto &layouts = view.llc.VisibleLayouts();
		const auto it = layouts.find(line);
		if (it == layouts.end() || !it->second || it->second->validity != LineLayout::ValidLevel::lines ||
			sub >= it->second->lines) {
			// Hiding a tab releases its visible layouts while the read lease
			// keeps the original byte valid. Never reuse it for a different row.
			if (_readLeases && _hiddenLeaseTop == topLine && _hiddenLeaseAnchor >= 0 &&
				pdoc->SciLineFromPosition(_hiddenLeaseAnchor) == line)
				return _hiddenLeaseAnchor;
			if (bounds.originalSubLine == sub && pdoc->SciLineFromPosition(bounds.originalTop) == line)
				return bounds.originalTop;
			return start;
		}
		return start + it->second->LineStart(static_cast<int>(sub));
	}

	void ScintillaWinUI::RefreshAfterReplacementRollback() noexcept
	{
		// Refresh restored layout without replacing the publication failure
		// with a secondary dispatcher/allocation error during cleanup.
		view.llc.Deallocate();
		RestoreSyntaxAfterRollback();
		try {
			if (_syntaxState) ResetSyntaxStyles();
			InvalidateTrackedScrollWidth();
			NeedWrapping();
			SetScrollBars();
			SetVerticalScrollPos();
			Redraw();
		} catch (...) {}
	}

	void ScintillaWinUI::RestoreSyntaxAfterRollback() noexcept
	{
		// A transient long line can pause the lexer. Recompute its
		// admission from the restored document, not the failed prefix.
		if (_syntaxState) {
			try {
				_syntaxState->Reset(*pdoc);
				pdoc->SetStyleStorage(_syntaxState->PauseReason() == EditorSyntaxPauseReason::None);
				if (pdoc->StyleStorageFailed()) PauseSyntaxForMemory();
			} catch (...) {
				try { PauseSyntaxForMemory(); } catch (...) {}
			}
		}
	}

	struct ReplacementViewport {
		Sci::Line topLine;
		Sci::Line documentLine = -1;
		Sci::Line subLine = 0;
		Sci::Position anchor = Sci::invalidPosition;
	};

	// Batch publication appends the entire undo group before observers see
	// its first text change. The normal per-action hook cannot capture the
	// group's initial selection, and the final projection arrives later.
	static void RememberReplacementSelections(EditModel &model, int start, const Selection &before,
		ReplacementViewport beforeView, ReplacementViewport afterView)
	{
		if (!FlagSet(model.undoSelectionHistoryOption, UndoSelectionHistoryOption::Enabled) ||
			!model.pdoc->IsCollectingUndo() || model.pdoc->UndoCurrent() <= start) return;
		model.EnsureModelState();
		if (!model.modelState) return;
		model.modelState->TruncateUndo(start);
		model.modelState->RememberSelectionForUndo(start, before);
		model.modelState->RememberSelectionOntoStack(start + 1, beforeView.topLine, before);
		model.modelState->RememberSelectionForRedoOntoStack(model.pdoc->UndoCurrent(), model.sel, afterView.topLine);
		model.needRedoRemembered = false;
		const bool scroll = FlagSet(model.undoSelectionHistoryOption, UndoSelectionHistoryOption::Scroll);
		if (!scroll && !before.IsRectangular() && !model.sel.IsRectangular()) return;
		const auto remember = [scroll](SelectionStack &stack, int index, ReplacementViewport viewport, const Selection &selection) {
			if (const auto entry = stack.find(index); entry != stack.end()) {
				if (!entry->second.replacementRectangle) entry->second.RememberRectangle(selection);
				if (!scroll) return;
				entry->second.documentLine = viewport.documentLine;
				entry->second.subLine = viewport.subLine;
				entry->second.replacementAnchor = viewport.anchor;
			}
		};
		remember(model.modelState->historyForUndo.stack, start + 1, beforeView, before);
		remember(model.modelState->historyForRedo.stack, model.pdoc->UndoCurrent(), afterView, model.sel);
	}

	static Sci::Position MapReplacementTop(const Document &source, const ReplacementBounds &bounds, Sci::Position top);

	void ScintillaWinUI::PublishInlineEdits(InlineEdits &edits, const Selection &mappedSelection, const ReplacementBounds &bounds)
	{
		if (_readLeases != 1 || pdoc->ReadLeaseCount() != 1 || pdoc->ConfiguredReadOnly()) winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		auto previous = sel;
		const auto undoStart = pdoc->UndoCurrent();
		const auto top = topLine;
		const auto offset = verticalOffset;
		const auto requestedOffset = DisplayVerticalOffset();
		ReplacementViewport beforeView{top}, afterView{top};
		// Inline edits preserve hard lines but can reflow the top paragraph.
		// Leave unrelated edits and independent session restores alone.
		if (Wrapping() && !_displayViewport && (!_viewportRestore || _viewportRestore->fromReplacement) && !bounds.viewport.empty()) {
			const auto anchor = TopDocumentPosition(bounds);
			const auto line = pdoc->SciLineFromPosition(anchor);
			const auto start = pdoc->LineStart(line);
			const auto sub = topLine - pcs->DisplayFromDoc(line);
			if ((_viewportRestore && _viewportRestore->replacementAnchor >= 0) ||
				((anchor > start || sub == 0) &&
				static_cast<Sci::Position>(bounds.viewport.front().oldStart) < pdoc->LineStart(line + 1))) {
				beforeView = {top, line, 0, anchor};
				afterView = {top, line, 0, MapReplacementTop(*pdoc, bounds, anchor)};
			}
		}
		TextInputNotification notification(*this);
		notification.BeginBatch();
		// Individual notifications must still invalidate measurements and
		// collect idle work. Avoid querying WinRT timers for every mutation.
		const auto finishBatch = [this]() noexcept {
			if (!std::exchange(batchSingleLineRedraw, false) || _idleFinalized) return false;
			NOTEPADS_EDITOR_TRACE(timers, InlineTimers);
			if (trackLineWidth && pendingWidthMeasure != WidthMeasure::none) EnsureWidthTicker();
			try { if (view.repaintLeadingLayouts) QueueLeadingLayoutWork(); }
			catch (...) { errorStatus = Status::Failure; }
			return true;
		};
		try {
			{
				NOTEPADS_EDITOR_TRACE(changes, InlineChanges);
				// Every edit invalidates the same row. Keep individual change
				// notifications, but submit the row to the surface only once.
				batchSingleLineRedraw = edits.edits.size() > 1 && paintState == PaintState::notPainting &&
					!Wrapping() && pdoc->LinesTotal() == 1;
				pdoc->PublishInlineEdits(edits, this);
				CancelReplacementRestore();
			}
			// The ordinary edit notifications moved the row carets but
			// deliberately retained the original thin rectangle corners.
			if (sel.selType == Selection::SelTypes::thin)
				sel.Rectangular() = mappedSelection.RectangularCopy();
			notification.CommitBatch();
		} catch (...) {
			if (finishBatch() && workNeeded.items != WorkItems::none) {
				try { SetIdle(true); } catch (...) { errorStatus = Status::Failure; }
			}
			sel = std::move(previous);
			SetTopLine(top, offset);
			RefreshAfterReplacementRollback();
			throw;
		}
		RetireReplacementGesture();
		const bool redrawLine = finishBatch();
		if (_idleFinalized) return;
		if (!_displayViewport && !_viewportRestore) ClampPanAfterEdit();
		NOTEPADS_EDITOR_TRACE(finalize, InlineFinalize);
		if (redrawLine && !redrawPendingText) {
			NOTEPADS_EDITOR_TRACE(redraw, InlineRedraw);
			try { InvalidateRange(0, pdoc->Length()); } catch (...) { errorStatus = Status::Failure; }
		}
		// A line-stable edit outside the viewport may not invalidate any
		// pixels. Keep the byte anchor current and deliver the pending UI
		// update even when no paint occurs. An earlier edit can also change
		// multiline syntax on screen. Never invalidate the committed edit
		// if scheduling presentation work fails.
		posTopLine = pdoc->LineStart(pcs->DocFromDisplay(topLine));
		bool moved = previous.Count() != sel.Count() || previous.Main() != sel.Main() ||
			!(previous.RectangularCopy() == sel.RectangularCopy());
		for (size_t i = 0; !moved && i < sel.Count(); ++i)
			moved = !(previous.Range(i) == sel.Range(i));
		// The same byte position can have a different UTF-16 ACP after
		// replacement. Classic TSF needs a fresh selection after the batch.
		notification.selectionPending = true;
		if (moved) {
			SelectionWritten(SelectionOrigin::Ordinary);
			ContainerNeedsUpdate(Update::Selection);
		}
		try {
			const bool restyle = _syntaxState && _syntaxState->PauseReason() == EditorSyntaxPauseReason::None &&
				!edits.edits.empty() && edits.edits.front().position < posTopLine;
			{
				NOTEPADS_EDITOR_TRACE(idle, InlineIdle);
				QueueIdleWork(restyle ? WorkItems::style : WorkItems::updateUI);
				if (restyle) Redraw();
			}
			{
				NOTEPADS_EDITOR_TRACE(history, InlineHistory);
				afterView.topLine = topLine;
				RememberReplacementSelections(*this, undoStart, previous, beforeView, afterView);
			}
			if (afterView.anchor >= 0) {
				NOTEPADS_EDITOR_TRACE(restore, InlineRestore);
				RestoreWrappedAnchor(afterView.anchor, requestedOffset);
			}
		} catch (...) { errorStatus = Status::Failure; }
	}

	// Resolve a newer top-line anchor in the leased source before swapping
	// documents. Only the containing range can require replay, using the
	// worker's already-prepared matcher and at most 8 KiB of source matches.
	static Sci::Position MapReplacementTop(const Document &source, const ReplacementBounds &bounds, Sci::Position top)
	{
		if (top == bounds.originalTop) return bounds.mappedTop;
		const auto &ranges = bounds.viewport;
		const auto next = std::upper_bound(ranges.begin(), ranges.end(), static_cast<uint32_t>(top),
			[](uint32_t pos, const ReplacementBounds::Span &range) { return pos < range.oldStart; });
		if (next == ranges.begin()) return top;
		const auto &range = *std::prev(next);
		const auto end = static_cast<Sci::Position>(range.oldEnd);
		if (top >= end) return static_cast<Sci::Position>(range.newEnd) + (top - end);
		if (top == static_cast<Sci::Position>(range.oldStart) || !bounds.viewportSearch || range.oldEnd - range.oldStart > bounds.viewportBytes)
			return range.newStart;
		CaseFolderUnicode folder;
		Sci::Position cursor = range.oldStart, mapped = range.newStart;
		while (cursor < top) {
			Sci::Position length{};
			const auto [found, resume] = bounds.viewportSearch->Next(source, cursor, 0, length, folder);
			if (found < 0) {
				if (resume >= top || resume <= cursor) break;
				mapped += resume - cursor;
				cursor = resume;
				continue;
			}
			if (found >= top) break;
			mapped += found - cursor;
			if (found + length > top) return mapped;
			mapped += bounds.insertedBytes;
			cursor = found + length;
		}
		return mapped + (top - cursor);
	}

	void ScintillaWinUI::PublishPreparedReplacement(Document &replacement, const char *previousText,
		std::unique_ptr<IContractionState> preparedContraction, bool leased, Selection *mappedSelection, ReplacementBounds const &bounds)
	{
		CancelSmoothScroll();
		if (leased ? _readLeases != 1 || pdoc->ReadLeaseCount() != 1 || pdoc->ConfiguredReadOnly() : _readLeases || pdoc->IsReadOnly())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		auto previousSelection = sel;
		const auto undoStart = pdoc->UndoCurrent();
		const auto previousTopLine = topLine;
		const auto previousVerticalOffset = verticalOffset;
		const auto previousTopPosition = posTopLine;
		// A restore requested during the worker lease may not have painted
		// yet. Map its document row and offset together. Keep the applied
		// coordinates above exclusively for rollback.
		const auto requestedOffset = DisplayVerticalOffset();
		const bool pendingAnchor = _viewportRestore && _viewportRestore->replacementAnchor >= 0;
		const bool pendingRow = mappedSelection && !pendingAnchor && _viewportRestore && _viewportRestore->documentLine >= 0;
		const auto top = pendingRow ? pdoc->LineStart(static_cast<Sci::Line>(
			std::min<int64_t>(_viewportRestore->documentLine, pdoc->LinesTotal() - 1))) : TopDocumentPosition(bounds);
		const auto previousLine = pendingAnchor || pendingRow ? pdoc->SciLineFromPosition(top) : pcs->DocFromDisplay(topLine);
		const auto mappedTop = mappedSelection && (top == bounds.originalTop || !bounds.viewport.empty()) ?
			MapReplacementTop(*pdoc, bounds, top) : Sci::invalidPosition;
		const auto mappedLine = mappedTop >= 0 ? replacement.SciLineFromPosition(mappedTop) : previousLine;
		const auto previousSubLine = pendingAnchor ? 0 : pendingRow ?
			static_cast<Sci::Line>(std::min<int64_t>(_viewportRestore->subLine, INT_MAX)) : topLine - pcs->DisplayFromDoc(previousLine);
		const bool anchored = Wrapping() && (previousSubLine == 0 || top != pdoc->LineStart(previousLine));
		const auto previousLeading = mappedSelection ? DisplayHorizontalOffset() : 0;
		const auto previousXOffset = xOffset;
		const auto previousHorizontalViewport = _horizontalViewport;
		const auto previousScrollWidth = scrollWidth;
		const auto previousMaximumLineWidth = view.lineWidthMaxSeen;
		const auto previousWrapPending = wrapPending;
		const auto previousScrollAfterWrap = scrollToAfterWrap;
		const bool optionalStyleStorage = pdoc->StyleStorageIsOptional();
		const bool previousStyleStorage = pdoc->HasStyleStorage();
		TextInputNotification notification(*this);
		notification.BeginBatch();
		pcs.swap(preparedContraction);
		try
		{
			pdoc->ReplaceWithPreparedDocument(replacement, previousText, this, &bounds);
			notification.CommitBatch();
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
			RefreshAfterReplacementRollback();
			throw;
		}
		// Logical publication has completed. Presentation failures cannot turn
		// committed content into a reported rejected/canceled transaction.
		if (_idleFinalized) return;
		lastXChosen.reset();
		_viewportRestore.reset();
		_displayViewport.reset();
		_horizontalViewport.reset();
		try
		{
			// Atomic publication cannot allocate optional styles in its synthetic
			// callbacks. Reconcile the current admission after commit, including
			// memory pauses reached while a worker was preparing the candidate.
			// A generic native lexer keeps its mandatory candidate storage.
			if (optionalStyleStorage || _syntaxState || _syntaxMemoryPaused)
			{
				const bool wantStyles = _syntaxState ? _syntaxState->PauseReason() == EditorSyntaxPauseReason::None :
					!_syntaxMemoryPaused && (pdoc->StyleStorageIsOptional() ? pdoc->HasStyleStorage() : previousStyleStorage);
				pdoc->SetStyleStorage(wantStyles);
				if (pdoc->StyleStorageFailed()) PauseSyntaxForMemory();
				else if (wantStyles) ResetSyntaxStyles();
			}
		}
		catch (...) { errorStatus = Status::Failure; }
		view.llc.Deallocate();
		view.ClearAllTabstops();
		try {
			if (mappedSelection) {
				sel = std::move(*mappedSelection);
				RetireReplacementGesture();
				SelectionWritten(SelectionOrigin::Ordinary);
				ContainerNeedsUpdate(Update::Selection);
				// Deliver text and selection together after the viewport is installed.
				notification.selectionPending = true;
				QueueIdleWork(WorkItems::updateUI);
			} else {
				RetireReplacementGesture();
				SetEmptySelection(0);
			}
			NeedWrapping();
			ResetTrackedScrollWidth();
			SetScrollBars();
			const auto restoredLine = std::min(mappedLine, pdoc->LinesTotal() - 1);
			if (mappedSelection) {
				// Scrolling can continue during preparation. Preserve a newer UI
				// anchor instead of overwriting it with the worker's old one.
				SetTopLine(std::min(pcs->DisplayFromDoc(restoredLine), MaxScrollPos()), requestedOffset);
				SetVerticalScrollPos();
				RestoreViewport(previousLeading, restoredLine, previousSubLine, requestedOffset, true);
				if (_viewportRestore) {
					_viewportRestore->fromReplacement = true;
					if (anchored) _viewportRestore->replacementAnchor = mappedTop;
				}
			}
			Redraw();
			if (leased) {
				RememberReplacementSelections(*this, undoStart, previousSelection,
					{previousTopLine, mappedSelection ? previousLine : -1, previousSubLine,
						mappedSelection && anchored ? top : Sci::invalidPosition},
					{topLine, mappedSelection ? restoredLine : -1, previousSubLine,
						anchored ? mappedTop : Sci::invalidPosition});
			}
		}
		catch (...) { errorStatus = Status::Failure; }
	}

	CallTipCallback::CallTipCallback(std::shared_ptr<WinUIEditor::Wrapper> const &wrapper, winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> const &scintilla)
	{
		_wrapper = wrapper;
		_surfaceGeneration = wrapper->SurfaceGeneration();
		_scintilla = scintilla;
	}

	IFACEMETHODIMP CallTipCallback::UpdatesNeeded()
	{
		return TextStoreBoundary([&]() -> HRESULT
		{
		if (_scintilla->_idleFinalized) return RO_E_CLOSED;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (_scintilla->_textStoreFault == 10) winrt::throw_hresult(E_ABORT);
		if (_scintilla->_textStoreFault == 11) throw std::bad_alloc();
#endif
		if (!_scintilla->IsActiveCallTip(_wrapper.get()) || _surfaceGeneration != _wrapper->SurfaceGeneration()) return S_OK;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		++_scintilla->DiagnosticCallTipSurfaceEntries;
#endif
		const auto native = _wrapper->VsisNative();
		if (!native) return RO_E_CLOSED;
		ULONG drawingBoundsCount = 0;
		HRESULT hr = native->GetUpdateRectCount(&drawingBoundsCount);
		if (FAILED(hr))
			return hr;

		std::unique_ptr<RECT[]> drawingBounds{ std::make_unique<RECT[]>(drawingBoundsCount) };
		hr = native->GetUpdateRects(drawingBounds.get(), drawingBoundsCount);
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
		});
	}

	void CallTipCallback::DrawBit(RECT const &drawingBounds)
	{
		if (!_scintilla->IsActiveCallTip(_wrapper.get()) || _surfaceGeneration != _wrapper->SurfaceGeneration()) return;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		++_scintilla->DiagnosticCallTipSurfaceEntries;
#endif
		const auto sisNativeWithD2D{ _wrapper->SisNativeWithD2D() };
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

			_wrapper->CreateGraphicsDevices(true);
			//InvalidateStyleRedraw(); // just Redraw() does not work
			return;
		}
		winrt::check_hresult(beginDrawHR);
		SurfaceDrawSession draw{ sisNativeWithD2D.get() };
		{
			const auto d2dDeviceContext{ _wrapper->D2dDeviceContext() };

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
			draw.PushClip(
				D2D1::RectF(
					static_cast<float>(drawingBounds.left), static_cast<float>(drawingBounds.top),
					static_cast<float>(drawingBounds.right), static_cast<float>(drawingBounds.bottom)
				));

			auto surf{ Scintilla::Internal::Surface::Allocate(Technology::DirectWrite) };
			surf->Init(d2dDeviceContext.get(), _wrapper.get());
			//surf->SetUnicodeMode(true); // Todo: Figure out what to make this
			//surf->SetDBCSMode(0);  // Todo: Figure out what to make this
			surf->SetMode(SurfaceMode{ 65001, false }); // Todo: Ensure these values are good
			//rcPaint = Scintilla::Internal::PRectangle(drawingBounds.left, drawingBounds.top, drawingBounds.right, drawingBounds.bottom);
			//Paint(surf.get(), rcPaint);
			_scintilla->ct.PaintCT(surf.get());

			surf->Release();

		}
		const auto result = draw.Finish();
		if (deviceLost(result)) { _wrapper->CreateGraphicsDevices(true); return; }
		winrt::check_hresult(result);
	}
}
