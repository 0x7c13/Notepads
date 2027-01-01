// Scintilla source code edit control
/** @file ScintillaWin.h
 ** Define functions from ScintillaWin.cxx that can be called from ScintillaDLL.cxx.
 **/
 // Copyright 1998-2018 by Neil Hodgson <neilh@scintilla.org>
 // The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#pragma once

#include "Wrapper.h"
#include "MainWrapper.h"
#include "CallTipWrapper.h"
#include "DisplayLineMap.h"
#include "SmoothScrollAnimation.h"
#include "NativeEditorState.h"
#include "TextStoreConversions.h"
#include <array>
#include <atomic>
#include <winrt/Windows.ApplicationModel.DataTransfer.h>
#include <winrt/WinUIEditor.h>

namespace WinUIEditor { class NativeDocumentJournal; class NativeJournalFile; struct JournalPrefix; }
namespace WinUIEditor { class SyntaxHighlightingState; }

namespace Scintilla::Internal {
	namespace TextStoreConversions { struct Replacement; struct TextChangeResult; }
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	struct TextStoreDeferredProbe;
	struct TextStoreReadonlyProbe;
#endif
	enum class ScrollEventType : int32_t
	{
		SmallDecrement = 0,
		SmallIncrement = 1,
		LargeDecrement = 2,
		LargeIncrement = 3,
		ThumbPosition = 4,
		ThumbTrack = 5,
		First = 6,
		Last = 7,
		EndScroll = 8,
	};

	class MouseWheelDelta {
		int wheelDelta = 0;
	public:
		bool Accumulate(int delta) noexcept {
			wheelDelta -= delta;
			return std::abs(wheelDelta) >= WHEEL_DELTA;
		}
		int Actions() noexcept {
			const int actions = wheelDelta / WHEEL_DELTA;
			wheelDelta = wheelDelta % WHEEL_DELTA;
			return actions;
		}
	};

	struct HorizontalScrollRange {
		int pageWidth;
		int documentWidth;
	};

	// TSF message queue
	class IMessage
	{
	public:
		IMessage() {}
		virtual ~IMessage() {}
		virtual uint8_t Type() const = 0;
	};

	class CallTipCallback;

	class ScintillaWinUI :
		public ScintillaBase,
		public ::winrt::implements<ScintillaWinUI, ::IVirtualSurfaceUpdatesCallbackNative, ITextStoreACP2, ITfContextOwnerCompositionSink>
	{
		friend class CallTipCallback;

	public:
		ScintillaWinUI(std::shared_ptr<WinUIEditor::MainWrapper> const &wrapper);
		// Deleted so ScintillaWinUI objects can not be copied.
		ScintillaWinUI(const ScintillaWinUI &) = delete;
		ScintillaWinUI(ScintillaWinUI &&) = delete;
		ScintillaWinUI &operator=(const ScintillaWinUI &) = delete;
		ScintillaWinUI &operator=(ScintillaWinUI &&) = delete;
		void DpiChanged();
		void BeforeWidthChange();
		void SizeChanged(int oldWidth, int oldHeight);
		void RestoreViewport(double horizontalOffset, int64_t documentLine, int64_t subLine, double verticalOffset, bool preservePreferredColumn);
		void SetDisplayViewport(int64_t row, double leadingOffset, double verticalOffset);
		void SetVerticalViewport(int64_t row, double offset);
		void ScrollBy(double horizontalDelta, double verticalDelta, bool animated);
		bool IsScrollAnimating() const noexcept { return _verticalScrollAnimation.Active() || _horizontalScrollAnimation.Active(); }
		void CancelScrollAnimation() noexcept { CancelSmoothScroll(); }
		double DisplayVerticalOffset() const noexcept;
		double DisplayHorizontalOffset() const noexcept;
		int64_t DisplayFirstVisibleRow() const noexcept;
		int64_t ViewportSourceByte();
        winrt::WinUIEditor::SourceViewportSpan GetSourceViewport();
        bool SetViewportBetweenSourcePositions(int64_t start, int64_t end, double progress);
        double VerticalScrollProgress() const;
        double VerticalScrollExtent() const;
        bool TrySetVerticalScrollProgress(double progress);
		void RevealSourceByte(int64_t position);
		bool IsViewportRestorePending() const noexcept {
			return _viewportRestore.has_value() || (_displayViewport && _displayViewport->pending);
		}
		void FocusChanged(bool focused);
		void ForgetCallTipWindow(WinUIEditor::Wrapper const *wrapper) noexcept;
		void PointerPressed(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers);
		void RightPointerPressed(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers);
		void PointerMoved(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers, winrt::DUI::PointerPoint const &pointerPoint);
		void PointerReleased(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers);
		void PointerWheelChanged(int delta, bool horizontal, winrt::Windows::System::VirtualKeyModifiers modifiers);
		void PointerExited();
		void HorizontalScroll(ScrollEventType event, int value);
		void Scroll(ScrollEventType event, double value);
		void KeyDown(winrt::Windows::System::VirtualKey key, winrt::Windows::System::VirtualKeyModifiers modifiers, bool const isExtendedKey, bool *handled);
		void StopTimers();
		bool IsAutoCompleteActive() const noexcept { return ac.Active(); }
		void CancelPopups() noexcept { ac.Cancel(); ct.CallTipCancel(); }
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		bool VisualTimersStoppedForDiagnostics() const {
			for (const auto &dispatcherTimer : { _caretTimer, _scrollTimer, _widenTimer, _dwellTimer, _idleTimer, _layoutTimer })
				if (dispatcherTimer.IsEnabled()) return false;
			return true;
		}
#endif
		void ResumeIdleWork();
		bool SetVisibleLayoutRetention(bool enabled) noexcept;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		void BenchmarkLeadingLayout(int64_t line, unsigned int threads, bool reuseTypography, uint64_t *results);
		uint32_t PendingLeadingLayouts() const noexcept;
		uint32_t LeadingPaintState(int64_t line) const noexcept;
		uint64_t LastCorrectLinePaint(int64_t line) const noexcept;
		double LastSelectionRight(int64_t line) const noexcept;
	uint64_t SnapshotCopyProgress(int64_t line) const noexcept;
	uint64_t FullLayoutStarted(int64_t line) const noexcept;
	void SnapshotCopyChunkLimit(uint32_t limit) noexcept;
		void FailLayoutAdoptions(uint32_t count) noexcept;
		void FailBackgroundStages(uint32_t stages) noexcept;
		uint32_t CompleteBetweenPaintPhases(int64_t line);
		uint64_t LayoutActivityState() const noexcept;
		void RunLayoutTickForTest() { OnLayoutTimerTick({}, {}); }
		bool CompareBackgroundGeometry(int64_t line, bool &pending);
		uint32_t ReferenceLineWidth(int64_t line);
#endif
		void SetSyntaxLexer(winrt::hstring const &name, winrt::array_view<winrt::hstring const> keywords,
			winrt::array_view<winrt::hstring const> propertyNames, winrt::array_view<winrt::hstring const> propertyValues);
		winrt::WinUIEditor::EditorSyntaxPauseReason SyntaxHighlightingPauseReason() const noexcept;
		void Finalize();
		void FinalizeAfterApartmentClosed() noexcept;
		void AcquireReadLease();
		void ReleaseReadLease() noexcept;
		std::atomic<bool> &InlinePaintHint() noexcept { return _inlinePaintHint; }
		void ResumeInlinePaint() noexcept;
		[[nodiscard]] std::shared_ptr<const void> AcquireLexerChangeLease();
		void ReleaseLexerChangeLease() noexcept { _lexerChangeLeases.fetch_sub(1, std::memory_order_acq_rel); }
		void RequireLexerChange() const;
		std::unique_ptr<WinUIEditor::EditorStateWriter> CaptureEditorState();
		void PublishEditorState(WinUIEditor::EditorState state);
		void ReplaceDocumentWithUndo(Document &replacement, int32_t undoToken);
		void CaptureReplacementViewport(ReplacementBounds &bounds) const noexcept;
		void PublishInlineEdits(InlineEdits &edits, const Selection &mappedSelection, const ReplacementBounds &bounds);
		void PublishPreparedReplacement(Document &replacement, const char *previousText, std::unique_ptr<IContractionState> contraction,
			bool leased = false, Selection *mappedSelection = nullptr, ReplacementBounds const &bounds = {});
		Selection CopySelectionState() const { return sel; }
		const Document &LeasedDocument() const;
		Document &DocumentForSaveSnapshot() const;
		void SetDisplayLineMap(std::vector<DisplayGap> gaps, std::vector<TintedLineRange> tints);
		void SetDisplayColours(unsigned int line, unsigned int gap, unsigned int hatch);
		void SetDisplayHighlight(int64_t row, int64_t count, unsigned int colour);
		std::shared_ptr<WinUIEditor::NativeDocumentJournal> PrepareJournalReplacement();
		uint64_t DocumentSequence() const noexcept;
		uint64_t DocumentRevision() const noexcept { return _documentRevision; }
		uint64_t SelectionRevision() const noexcept { return selectionRevision; }
		void ResetSelectionSlots(size_t count) {
			CancelSmoothScroll();
			CancelReplacementRestore();
			const bool moved = sel.MainCaret() != 0 || sel.MainAnchor() != 0;
			sel.ResetSelectionSlots(count);
			ContainerNeedsUpdate(Scintilla::Update::Selection);
			Redraw();
			if (moved) ClaimSelection();
		}
		uint64_t DocumentAttachmentGeneration() const noexcept { return _documentAttachmentGeneration; }
		bool IsSelectionFromScroll() const noexcept;
		Range AutomationUnitRange(Sci::Position position, bool word);
		std::wstring GetSearchWord(Sci::Position maxBytes) const;
		Range AutomationFindText(Sci::Position start, Sci::Position end, std::wstring_view text, bool backward, bool ignoreCase);
		Sci::Position AutomationCharacterBoundary(Sci::Position position, int direction) const noexcept;
		std::wstring AutomationText(Sci::Position start, Sci::Position end) const;
		std::wstring DecodeDocumentText(std::string_view text) const;
		std::pair<Range, Sci::Position> FindLiteralSlice(Sci::Position start, const LiteralPattern &pattern, Sci::Position reverseOrigin, bool singleSlice, LiteralSearch *stream);
		std::pair<Sci::Line, Sci::Line> AutomationVisibleDisplayRows();
		std::vector<Range> AutomationVisibleLineRanges();
		std::vector<PRectangle> AutomationRangeRectangles(Sci::Position start, Sci::Position end, bool *clipped = nullptr);
		PRectangle GutterRectangle() const { return vs.MarginRectangle(GetClientRectangle(), BidirectionalR2L()); }
		bool HasJournal() const noexcept;
		bool HasTextStoreLock() const noexcept { return _lock != NONE; }
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		winrt::Windows::Foundation::IAsyncAction ProbeRetireWaitingForUnlock(
			std::function<winrt::Windows::Foundation::IAsyncAction()> wait, std::function<void()> retire);
		unsigned int DiagnosticCallTipInputEntries{}, DiagnosticCallTipSurfaceEntries{};
		bool OwnsCallTipForDiagnostics() const noexcept { return _callTipWrapper && _callTipWrapper.get() == ct.wCallTip.GetID(); }
		std::function<void(bool, bool, uint64_t)> DiagnosticListNotifyCompletion;
		WinUIEditor::CallTipWrapper *CallTipForDiagnostics() const noexcept {
			return static_cast<WinUIEditor::CallTipWrapper *>(ct.wCallTip.GetID());
		}
		bool CompletionWindowsRetiredForDiagnostics() const noexcept {
			return !ac.Active() && !ac.lb->Created() && !ct.wCallTip.Created() && !ct.wDraw.Created();
		}
#endif
		bool IsComposing() const noexcept { return _compositionCount != 0; }
		void StartJournal(std::shared_ptr<WinUIEditor::NativeJournalFile> file, uint64_t sequence, bool rotate);
		WinUIEditor::JournalPrefix AcquireJournalPrefix();
		std::shared_ptr<WinUIEditor::NativeJournalFile> ActiveJournalFile() const noexcept;
		void StopJournals() noexcept;
		std::vector<std::shared_ptr<WinUIEditor::NativeJournalFile>> StopJournal();
		~ScintillaWinUI();
		void CharacterReceived(char16_t character);
		bool ShouldShowContextMenu(winrt::Windows::Foundation::Point const &point);
		bool IsActiveCallTip(WinUIEditor::Wrapper const *wrapper) const noexcept;
		void HandleCallTipClick(WinUIEditor::Wrapper const *wrapper, winrt::Windows::Foundation::Point const &point);
		void HandleCallTipPointerMove(WinUIEditor::Wrapper const *wrapper, winrt::Windows::Foundation::Point const &point);

		sptr_t GetTextLength();
		sptr_t GetText(uptr_t wParam, sptr_t lParam);
		bool SetText(std::wstring_view const &text);
		void PasteText(std::wstring_view text);

		void StyleSetForeTransparent(int style, ColourRGBA color);
		void StyleSetBackTransparent(int style, ColourRGBA color);
		void SetCallTipHoverColor(ColourRGBA color);
		void SetCallTipBackgroundColorTransparent(ColourRGBA color);
		void PublicInvalidateStyleRedraw();
		void StyleClearCustom();
		void SetFoldMarginColorTransparent(bool useSetting, ColourRGBA back);
		void SetFoldMarginHiColorTransparent(bool useSetting, ColourRGBA fore);

		void SetWndProc(std::function<LRESULT(winrt::Windows::Foundation::IInspectable const &, UINT, WPARAM, LPARAM)> wndProc);
		void SetWndProcTag(winrt::Windows::Foundation::IInspectable const &tag);

		void DragEnter(winrt::Windows::ApplicationModel::DataTransfer::DataPackageView const &dataView, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation const &allowedOperations, winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers const &modifiers, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation &operation);
		void DragOver(winrt::Windows::Foundation::Point const &point, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation const &allowedOperations, winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers const &modifiers, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation &operation);
		void DragLeave();
		winrt::Windows::Foundation::IAsyncOperation<winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation> DropAsync(winrt::Windows::Foundation::Point point, winrt::Windows::ApplicationModel::DataTransfer::DataPackageView dataView, winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation allowedOperations, winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers modifiers);
		winrt::hstring GetDragData() const;
		static sptr_t DirectFunction(sptr_t ptr, UINT iMessage, uptr_t wParam, sptr_t lParam);
		static sptr_t DirectStatusFunction(sptr_t ptr, UINT iMessage, uptr_t wParam, sptr_t lParam, int *pStatus);
		sptr_t WndProc(Message iMessage, uptr_t wParam, sptr_t lParam) override;

	private:
		std::atomic<unsigned int> _readLeases{ 0 };
		std::atomic<bool> _inlinePaintHint{};
		// UI thread only. A complete reload supersedes the old pixels, but
		// even repeated reloads may skip at most two callbacks per drawn tile.
		enum class InlinePaintState { available, deferred, reloaded, mustPaint };
		InlinePaintState _inlinePaintState = InlinePaintState::available;
		void NoteInlinePaintReload() noexcept;
		bool TryDeferInlinePaint() noexcept;
		Sci::Position _hiddenLeaseAnchor = Sci::invalidPosition;
		Sci::Line _hiddenLeaseTop = -1;
		void RememberHiddenLeaseAnchor() noexcept;
		std::atomic<unsigned int> _lexerChangeLeases{ 0 };
		std::shared_ptr<WinUIEditor::CallTipWrapper> _callTipWrapper;
		std::shared_ptr<WinUIEditor::NativeDocumentJournal> _journal;
		std::vector<std::shared_ptr<WinUIEditor::NativeJournalFile>> _retiringJournals;
		uint64_t _documentSequence{};
		uint64_t _documentRevision{};
		// Byte range of an already scanned run of regional indicators.
		mutable std::pair<int32_t, int32_t> _regionalRun{};
		uint64_t _documentAttachmentGeneration{};
		bool _settingDocumentPointer{};
		bool _committingDocumentPointer{};
		void CheckDocumentChange() const;
		struct ScrollSelectionStamp { uint64_t attachment, document, selection; };
		std::optional<ScrollSelectionStamp> _scrollSelection;
		void MarkSelectionFromScroll() noexcept;
		void SelectionWritten(SelectionOrigin origin) noexcept override;
		void UpdateScrollBarLayout();
		bool _tsfCore;

		bool hasOKText{ false };

		std::function<LRESULT(winrt::Windows::Foundation::IInspectable const &, UINT, WPARAM, LPARAM)> _wndProc;
		winrt::weak_ref<winrt::Windows::Foundation::IInspectable> _wndProcTag;
		LRESULT SendMessage(UINT msg, WPARAM wParam, LPARAM lParam);

		Sci::Position AcpToDocPosition(Sci::Position acp, bool *acpWithinSurrogatePair = nullptr);
		Sci::Position DocPositionToAcp(Sci::Position docPosition);

		void ProcessMessage(std::unique_ptr<IMessage> const &message);
		void ProcessKeyDownMessage(winrt::Windows::System::VirtualKey key, winrt::Windows::System::VirtualKeyModifiers modifiers, bool const isExtendedKey, bool *handled);
		void ProcessPointerPressedMessage(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers);
		void ProcessRightPointerPressedMessage(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers);
		void ProcessPointerMovedMessage(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers, winrt::DUI::PointerPoint const &pointerPoint);
		void ProcessPointerReleasedMessage(winrt::Windows::Foundation::Point const &point, uint64_t timestamp, winrt::Windows::System::VirtualKeyModifiers modifiers);
		void ProcessNotifyMessage(uptr_t wParam, NotificationData const &notificationData, bool notifyTsf, TextStoreConversions::DocumentTextChange textChange);
		void ReplayHistory(bool redo);
		void Undo() override { ReplayHistory(false); }
		void Redo() override { ReplayHistory(true); }
		void NotifyModified(Document *document, DocModification modification, void *userData) override;
		void NotifyGroupCompleted(Document *document, void *userData) noexcept override;
		void NotifyTransactionAborted(Document *document, void *userData) noexcept override;
		TextStoreConversions::DocumentTextChangeWindow _beforeTextChange;
		TextStoreConversions::DocumentTextChange _pendingTextChange;
		Document *_beforeTextChangeDocument{};
		uint64_t _beforeTextChangeAttachment{};
		void ProcessCharacterReceivedMessage(char16_t character);
		winrt::DUI::PointerPoint _dragPointer{ nullptr };
		uint64_t _dragGeneration{};
		struct DragSource {
			uint64_t revision, attachment, generation;
			Selection::SelTypes shape;
			size_t main;
			SelectionRange corners;
			std::vector<SelectionRange> ranges;
			std::string text;
			bool hasNul;
		};
		std::shared_ptr<const DragSource> _dragSource;
		void CaptureDragSource();
		bool DragSourceCurrent(const DragSource &source) const noexcept;
		void CompleteExternalMove(const DragSource &source);

		Scintilla::KeyMod WindowsModifiers(winrt::Windows::System::VirtualKeyModifiers modifiers);
		void AddWString(std::wstring_view wsv, CharacterSource charSource); // win32
		std::string EncodeWString(std::wstring_view wsv);
		wchar_t lastHighSurrogateChar{ 0 }; // win32
		bool lastKeyDownConsumed{ false }; // win32?
		void ImeEndComposition();
		std::queue<std::unique_ptr<IMessage>> msgq{}; //31
		std::queue<std::unique_ptr<IMessage>> notifyq{}; //3000
		void ProcessQueues();
		bool _shouldNotifyTsf{ true };
		struct TextInputNotification;
		TextInputNotification *_textInputNotification{};
		std::unique_ptr<TextInputNotification> _peerReplacementNotification;
		bool _fromNotifyQueue{ false };
		Sci::Position _multiInsert{ 0 };
		Sci::Position _multiCorrect{ 0 };

		// Zoom alone retains a discrete wheel accumulator.
		MouseWheelDelta zoomWheelDelta{};
		SmoothScrollAnimation<VerticalScrollGeometry> _verticalScrollAnimation;
		SmoothScrollAnimation<HorizontalScrollGeometry> _horizontalScrollAnimation;
		uint64_t _scrollAnimationRevision{};
		winrt::DUX::Media::CompositionTarget::Rendering_revoker _scrollRenderingRevoker{};
		winrt::Windows::UI::ViewManagement::UISettings _scrollSettings{nullptr};
		void CancelSmoothScroll() noexcept;
		void CancelReplacementRestore() noexcept;
		std::optional<Sci::Line> VerticalWrapCandidate();
		void CancelWrapReservation();
		void RememberVisibleCaret();
		void KeepCaretRowVisible(int oldWidth, int oldHeight);
		bool _deferWrapIdle{};
		bool _revealCaretAfterReflow{};
		bool _skipOriginReflow{};
		Sci::Position TopDocumentPosition(const ReplacementBounds &bounds) const noexcept;
		void RestoreWrappedAnchor(Sci::Position anchor, double offset) override;
		bool BeginScrollInteraction(bool horizontal = false, bool vertical = true);
		HorizontalScrollGeometry HorizontalGeometry() const;
		void AdvanceSmoothScroll(bool finish = false);

		winrt::Windows::UI::Text::Core::CoreTextEditContext _editContext{ nullptr };
		winrt::Windows::UI::Text::Core::CoreTextServicesManager::InputLanguageChanged_revoker _inputLanguageChangedRevoker{};
		winrt::Windows::UI::Text::Core::CoreTextEditContext::TextRequested_revoker _textRequestedRevoker{};
		winrt::Windows::UI::Text::Core::CoreTextEditContext::SelectionRequested_revoker _selectionRequestedRevoker{};
		winrt::Windows::UI::Text::Core::CoreTextEditContext::FocusRemoved_revoker _focusRemovedRevoker{};
		winrt::Windows::UI::Text::Core::CoreTextEditContext::TextUpdating_revoker _textUpdatingRevoker{};
		winrt::Windows::UI::Text::Core::CoreTextEditContext::SelectionUpdating_revoker _selectionUpdatingRevoker{};
		winrt::Windows::UI::Text::Core::CoreTextEditContext::FormatUpdating_revoker _formatUpdatingRevoker{};
		winrt::Windows::UI::Text::Core::CoreTextEditContext::LayoutRequested_revoker _layoutRequestedRevoker{};
		winrt::Windows::UI::Text::Core::CoreTextEditContext::CompositionStarted_revoker _compositionStartedRevoker{};
		winrt::Windows::UI::Text::Core::CoreTextEditContext::CompositionCompleted_revoker _compositionCompletedRevoker{};
		void OnTextRequested(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextTextRequestedEventArgs const &args);
		void OnSelectionRequested(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextSelectionRequestedEventArgs const &args);
		void OnFocusRemoved(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::Foundation::IInspectable const &args);
		void OnTextUpdating(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextTextUpdatingEventArgs const &args);
		void OnSelectionUpdating(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextSelectionUpdatingEventArgs const &args);
		void OnFormatUpdating(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextFormatUpdatingEventArgs const &args);
		HRESULT QueryTextExtent(TsViewCookie, LONG, LONG, RECT *, BOOL *, WinUIEditor::Wrapper::WindowBounds &);
		HRESULT QueryScreenExtent(TsViewCookie, RECT *, WinUIEditor::Wrapper::WindowBounds &);
		void OnLayoutRequested(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextLayoutRequestedEventArgs const &args);
		void OnCompositionStarted(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextCompositionStartedEventArgs const &args);
		void OnCompositionCompleted(winrt::Windows::UI::Text::Core::CoreTextEditContext const &sender, winrt::Windows::UI::Text::Core::CoreTextCompositionCompletedEventArgs const &args);
		void OnInputLanguageChanged(winrt::Windows::UI::Text::Core::CoreTextServicesManager const &, winrt::Windows::Foundation::IInspectable const &);
		void CompleteCoreTextComposition();
		bool TsfCoreLock(DWORD lock) noexcept;
		HRESULT TextStoreWriteAccess() const noexcept;
		void TsfCoreUnlock(bool deferQueues = false);
		void ScheduleTextStoreQueues(bool pendingLock = false);
		void RetireTextStoreQueues() noexcept;
		HRESULT DispatchTextStoreQueues() noexcept;
		HRESULT GrantTextStoreLock(DWORD access, HRESULT *sessionResult, bool *delivered = nullptr);
		bool _textStoreDrainScheduled{}, _drainingTextStoreQueues{}, _processingTextStoreQueues{};
		unsigned int _requestLockDepth{};
		winrt::DUX::DispatcherTimer _textStoreQueueTimer{};
		winrt::DUX::DispatcherTimer::Tick_revoker _textStoreQueueTickRevoker{};
		// Own only a successfully acquired TSF/CoreText lock. Finish keeps drain
		// failures visible; destruction protects an exception already in flight.
		class TextStoreLockSession
		{
			ScintillaWinUI *_owner{};
			bool _deferQueues{}, _previousNotifyOrigin{};
		public:
			TextStoreLockSession(ScintillaWinUI &owner, DWORD lock, bool acquire = true, bool deferQueues = false) noexcept;
			TextStoreLockSession(const TextStoreLockSession &) = delete;
			TextStoreLockSession &operator=(const TextStoreLockSession &) = delete;
			~TextStoreLockSession() noexcept;
			explicit operator bool() const noexcept { return _owner != nullptr; }
			void Finish();
		};
		bool ReadTextRange(LONG start, LONG end, std::wstring &text);
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		sptr_t ProbeTextStoreRead(sptr_t parameter);
		sptr_t ProbeTextStoreLock();
		sptr_t ProbeTextStoreBoundaries();
		sptr_t ProbeTextStoreDeferred(sptr_t mode);
		sptr_t ProbeRetiredTextServices(sptr_t mode);
		sptr_t ProbeNativeAdmissions();
		sptr_t ProbeTextStoreGeometry();
		sptr_t ProbeTextStoreOutputs();
		sptr_t ProbeTextStorePostReview(sptr_t mode);
		winrt::Windows::Foundation::IAsyncAction ProbePasteContentAsync(sptr_t mode);
		winrt::Windows::Foundation::IAsyncAction ProbeDragAsync(sptr_t mode);
		winrt::Windows::Foundation::IAsyncAction _transferProbeOperation{nullptr};
		std::shared_ptr<TextStoreDeferredProbe> _textStoreDeferredProbe;
		std::shared_ptr<TextStoreReadonlyProbe> _textStoreReadonlyProbe;
		uint8_t _textStoreFault{};
		bool _probeSelectionCapture{};
		bool _failReplacementAfterDelete{};
#endif
		void SetTextStoreSelection(Sci::Position caretPosition, Sci::Position anchorPosition);
		bool TryTextStoreReplacement(Sci::Position documentLength, LONG start, LONG end, ULONG length,
			TextStoreConversions::Replacement &result);
		HRESULT SetTextWithResult(LONG acpStart, LONG acpEnd, const WCHAR *text, ULONG length,
			TextStoreConversions::TextChangeResult &result, bool trackMultiEcho, std::array<LONG, 2> *outside = nullptr);
		bool FinishCoreTextComposition();
		bool HasRectangularPreeditRanges() const noexcept override;
		bool InRectangularPreedit(LONG start, LONG end) const noexcept;
		bool SelectRectangularInput(Sci::Position begin, Sci::Position finish);

		winrt::com_ptr<ITfThreadMgr2> _tfThreadManager{ nullptr };
		winrt::com_ptr<ITfDocumentMgr> _tfDocumentManager{ nullptr };
		winrt::com_ptr<ITfContext> _tfContext{ nullptr };
		winrt::com_ptr<IUnknown> _sinkUnk{ nullptr };
		winrt::com_ptr<ITextStoreACPSink> _tfTextStoreACPSink{ nullptr };
		DWORD  _textStoreSinkMask{ 0 };
		uint64_t _textStoreSinkGeneration{}, _activeTextStoreSinkGeneration{};
		TfEditCookie _tfEditCookie{ 0 };
		TfClientId _tfClientId{ 0 };
		unsigned int _compositionCount{ 0 };
		// CoreText brackets all preedit updates, including the final replacement.
		// Keep that edit in one native undo group, without copying document text.
		struct CoreTextComposition {
			Selection originalSelection;
			int undoStart;
			bool cancel{ false };
			// Only an unchanged composition may reselect the last preedit.
			LONG inputStart{}, inputEnd{};
			uint64_t documentRevision{}, inputSelectionRevision{};
			UndoGroup undo;
			CoreTextComposition(Document *document, const Selection &selection) :
				originalSelection(selection),
				undoStart(document->IsCollectingUndo() ? document->UndoCurrent() : -1),
				undo(document) {}
		};
		std::unique_ptr<CoreTextComposition> _coreTextComposition;
		enum LockTypes
		{
			NONE = 0,
			READONLY = TS_LF_READ,
			READWRITE = TS_LF_READWRITE
		} _lock{ NONE }, _lockAsync{ NONE }, _deferredLock{ NONE };
		IFACEMETHOD(AdviseSink)(const IID &, IUnknown *, DWORD) override;
		IFACEMETHOD(UnadviseSink)(IUnknown *) override;
		IFACEMETHOD(RequestLock)(DWORD, HRESULT *) override;
		IFACEMETHOD(GetStatus)(TS_STATUS *) override;
		IFACEMETHOD(QueryInsert)(LONG, LONG, ULONG, LONG *, LONG *) override;
		IFACEMETHOD(GetSelection)(ULONG, ULONG, TS_SELECTION_ACP *, ULONG *) override;
		IFACEMETHOD(SetSelection)(ULONG, const TS_SELECTION_ACP *) override;
		IFACEMETHOD(GetText)(LONG, LONG, WCHAR *, ULONG, ULONG *, TS_RUNINFO *, ULONG, ULONG *, LONG *) override;
		IFACEMETHOD(SetText)(DWORD, LONG, LONG, const WCHAR *, ULONG, TS_TEXTCHANGE *) override;
		IFACEMETHOD(GetFormattedText)(LONG, LONG, IDataObject **) override;
		IFACEMETHOD(GetEmbedded)(LONG, const GUID &, const IID &, IUnknown **) override;
		IFACEMETHOD(QueryInsertEmbedded)(const GUID *, const FORMATETC *, BOOL *) override;
		IFACEMETHOD(InsertEmbedded)(DWORD, LONG, LONG, IDataObject *, TS_TEXTCHANGE *) override;
		IFACEMETHOD(InsertTextAtSelection)(DWORD, const WCHAR *, ULONG, LONG *, LONG *, TS_TEXTCHANGE *) override;
		IFACEMETHOD(InsertEmbeddedAtSelection)(DWORD, IDataObject *, LONG *, LONG *, TS_TEXTCHANGE *) override;
		IFACEMETHOD(RequestSupportedAttrs)(DWORD, ULONG, const TS_ATTRID *) override;
		IFACEMETHOD(RequestAttrsAtPosition)(LONG, ULONG, const TS_ATTRID *, DWORD) override;
		IFACEMETHOD(RequestAttrsTransitioningAtPosition)(LONG, ULONG, const TS_ATTRID *, DWORD) override;
		IFACEMETHOD(FindNextAttrTransition)(LONG, LONG, ULONG, const TS_ATTRID *, DWORD, LONG *, BOOL *, LONG *) override;
		IFACEMETHOD(RetrieveRequestedAttrs)(ULONG, TS_ATTRVAL *, ULONG *) override;
		IFACEMETHOD(GetEndACP)(LONG *) override;
		IFACEMETHOD(GetActiveView)(TsViewCookie *) override;
		IFACEMETHOD(GetACPFromPoint)(TsViewCookie, const POINT *, DWORD, LONG *) override;
		IFACEMETHOD(GetTextExt)(TsViewCookie, LONG, LONG, RECT *, BOOL *) override;
		IFACEMETHOD(GetScreenExt)(TsViewCookie, RECT *) override;

		IFACEMETHOD(OnEndComposition)(ITfCompositionView *pComposition);
		IFACEMETHOD(OnStartComposition)(ITfCompositionView *pComposition, BOOL *pfOk);
		IFACEMETHOD(OnUpdateComposition)(ITfCompositionView *pComposition, ITfRange *pRangeNew);

		std::shared_ptr<::WinUIEditor::MainWrapper> _mainWrapper{ nullptr };

		// Timer implementation
		bool CanRunVisualTimers() const noexcept;
		// Todo: Planning to not use XAML APIs on the Scintilla side, so replace DispatcherTimer with something that works outside of XAML
		// Candidates include DispatcherQueueTimer (not available on 1703) or ThreadPoolTimer, which should work in UWP and WinUI 3
		// TickReason: caret, scroll, widen, dwell, platform (unused?)
		winrt::DUX::DispatcherTimer _caretTimer{};
		winrt::DUX::DispatcherTimer _scrollTimer{};
		winrt::DUX::DispatcherTimer _widenTimer{};
		winrt::DUX::DispatcherTimer _dwellTimer{};
		winrt::DUX::DispatcherTimer _idleTimer{};
		winrt::DUX::DispatcherTimer _layoutTimer{};
		winrt::DUX::DispatcherTimer::Tick_revoker _layoutTickRevoker{};
		winrt::DUX::DispatcherTimer::Tick_revoker _idleTickRevoker{};
		bool _idleSuspended{};
		bool _redrawPendingLeadingLayouts{};
		bool _textPrefetchInPaint{};
		bool _textPrefetchRequested{};
		struct ViewportRestore {
			double horizontalOffset;
			int64_t documentLine;
			int64_t subLine;
			double verticalOffset;
			bool fromReplacement{};
			Sci::Position replacementAnchor = Sci::invalidPosition;
		};
		std::optional<ViewportRestore> _viewportRestore;
		// Ordinary RTL views retain their actual leading-edge distance across
		// lazy measurement. Diff separately retains unclamped peer requests.
		struct HorizontalViewport {
			double rightOrigin;
			double scale;
			int appliedX;
			double LeadingOffset() const noexcept { return (rightOrigin - appliedX) / scale; }
		};
		std::optional<HorizontalViewport> _horizontalViewport;
		bool _applyingHorizontalViewport{};
		void CaptureHorizontalViewport();
		void ReconcileHorizontalViewport() override;
		double HorizontalRightOrigin() const;
		int ProjectHorizontalOffset(double leadingOffset) const;
		// Diff viewports keep a logical leading-edge offset independently of
		// each pane's measured canvas. A clamped projection retains its intent.
		struct DisplayViewport {
			int64_t row;
			double leadingOffset;
			double verticalOffset;
			int appliedX;
			Sci::Line appliedTop;
			double appliedOffset;
			double rightOrigin;
			double scale;
			bool pending;
		};
		std::optional<DisplayViewport> _displayViewport;
		uint64_t _displayViewportRevision{};
		std::pair<bool, bool> _layoutScrollBars{};
		bool PrepareViewportRestore();
		bool PrepareDisplayViewport();
		bool _idleFinalized{};
		std::shared_ptr<WinUIEditor::SyntaxHighlightingState> _syntaxState;
		bool _syntaxMemoryPaused{};
		void PauseSyntaxForMemory();
		void ResetSyntaxStyles();
		void RestoreSyntaxAfterRollback() noexcept;
		void RefreshAfterReplacementRollback() noexcept;
		void NotifyStylingCompleted(Document *document, void *userData) override;
		bool SetIdle(bool enabled) override;
		void QueueLeadingLayoutWork() override;
		void OnLayoutTimerTick(winrt::Windows::Foundation::IInspectable const &, winrt::Windows::Foundation::IInspectable const &);
		Sci::Position CharacterStep(Sci::Position position, int direction) const noexcept override;
		void QueueIdleWork(WorkItems items, Sci::Position upTo = 0) override;
		void IdleWork() override;
		void OnIdleTimerTick(winrt::Windows::Foundation::IInspectable const &sender, winrt::Windows::Foundation::IInspectable const &args);
		void OnCaretTimerTick(winrt::Windows::Foundation::IInspectable const &sender, winrt::Windows::Foundation::IInspectable const &args);
		void OnScrollTimerTick(winrt::Windows::Foundation::IInspectable const &sender, winrt::Windows::Foundation::IInspectable const &args);
		void OnWidenTimerTick(winrt::Windows::Foundation::IInspectable const &sender, winrt::Windows::Foundation::IInspectable const &args);
		void OnDwellTimerTick(winrt::Windows::Foundation::IInspectable const &sender, winrt::Windows::Foundation::IInspectable const &args);
		winrt::DUX::DispatcherTimer::Tick_revoker _caretTickRevoker{};
		winrt::DUX::DispatcherTimer::Tick_revoker _scrollTickRevoker{};
		winrt::DUX::DispatcherTimer::Tick_revoker _widenTickRevoker{};
		winrt::DUX::DispatcherTimer::Tick_revoker _dwellTickRevoker{};
		winrt::DUX::DispatcherTimer GetTimerForReason(TickReason reason);

		virtual bool FineTickerRunning(TickReason reason) override;
		virtual void FineTickerStart(TickReason reason, int millis, int tolerance) override;
		virtual void FineTickerCancel(TickReason reason) override;
		void ScrollText(Sci::Line linesToMove) override;
		virtual void SetVerticalScrollPos() override;
		virtual void SetHorizontalScrollPos() override;
		void HorizontalScrollToClamped(int xPos);
		[[nodiscard]] HorizontalScrollRange GetHorizontalScrollRange() const;
		virtual bool ModifyScrollBars(Sci::Line nMax, Sci::Line nPage) override;
		void SetScrollBars() override;
		bool ChangeHorizontalScrollRange(int nMin, int nMax, UINT nPage) noexcept;
		void ChangeScrollPos(int barType, double pos);
		virtual std::unique_ptr<CaseFolder> CaseFolderForEncoding() override;
		virtual std::string CaseMapString(const std::string &s, CaseMapping caseMapping) override;
		virtual void Copy() override;
		virtual void Paste() override;
		winrt::fire_and_forget PasteAsync();
		bool CanPasteText() const noexcept;
		winrt::Windows::Foundation::IAsyncAction PasteContentAsync(winrt::Windows::ApplicationModel::DataTransfer::DataPackageView content);
		virtual void ClaimSelection() override;
		virtual void NotifyChange() override;
		virtual void NotifyFocus(bool focus) override;
		void ListNotify(ListBoxEvent *event) override;
		virtual void NotifyParent(Scintilla::NotificationData scn) override;
		virtual void CopyToClipboard(const SelectionText &selectedText) override;
		virtual void SetMouseCapture(bool on) override;
		virtual bool HaveMouseCapture() override;
		[[nodiscard]] virtual bool ValidCodePage(int codePage) const override;
		[[nodiscard]] virtual std::string UTF8FromEncoded(std::string_view encoded) const override;
		[[nodiscard]] virtual std::string EncodedFromUTF8(std::string_view utf8) const override;
		virtual Scintilla::sptr_t DefWndProc(Scintilla::Message iMessage, Scintilla::uptr_t wParam, Scintilla::sptr_t lParam) override;
		virtual void CreateCallTipWindow(PRectangle rc) override;
		virtual void AddToPopUp(const char *label, int cmd = 0, bool enabled = true) override;
		IFACEMETHOD(UpdatesNeeded)() override;
		void DrawBit(RECT const &drawingBounds);
		[[nodiscard]] UINT CodePageOfDocument() const noexcept;
		bool CanMutateForDrag() const noexcept;
		winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation EffectFromState(winrt::Windows::ApplicationModel::DataTransfer::DataPackageOperation const &allowedOperations, winrt::Windows::ApplicationModel::DataTransfer::DragDrop::DragDropModifiers const &grfKeyState) const noexcept;
		void StartDrag() override;
		winrt::fire_and_forget DoDragAsync();
		sptr_t OnSetDocPointer(uptr_t wParam, sptr_t lParam);
	};

	class CallTipCallback : public ::winrt::implements<CallTipCallback, ::IVirtualSurfaceUpdatesCallbackNative>
	{
	public:
		CallTipCallback(std::shared_ptr<WinUIEditor::Wrapper> const &wrapper, winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> const &scintilla);
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		void DrawForDiagnostics(RECT const &rectangle) { DrawBit(rectangle); }
#endif
	private:
		winrt::com_ptr<Scintilla::Internal::ScintillaWinUI> _scintilla;
		IFACEMETHOD(UpdatesNeeded)() override;
		void DrawBit(RECT const &drawingBounds);
		std::shared_ptr<::WinUIEditor::Wrapper> _wrapper{ nullptr };
		uint64_t _surfaceGeneration{};
	};
}
