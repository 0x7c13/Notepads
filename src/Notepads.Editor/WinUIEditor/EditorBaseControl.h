// Copyright 2026 by Breece Walker
// See src/Notepads.Editor/LICENSE for the original WinUIEdit license.
//
// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#pragma once

#include "EditorBaseControl.g.h"

#include "ScintillaWin.h"
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
#include "ScintillaCall.h"
#endif
#include "Wrapper.h"
#include "MainWrapper.h"
#include "DisplayLineMap.h"
#include <atomic>

namespace winrt::WinUIEditor::implementation
{
	struct EditorBaseControl : EditorBaseControlT<EditorBaseControl>
	{
		EditorBaseControl();
		~EditorBaseControl();
		static winrt::fire_and_forget final_release(std::unique_ptr<EditorBaseControl> self) noexcept;

		WinUIEditor::Editor Editor();
		WinUIEditor::EditorUtf8Reader AcquireSaveReader();
        static uint32_t VerticalWheelScrollLines();
		bool IsComposing() const noexcept { return _scintilla->IsComposing(); }
		bool HasTextStoreLock() const noexcept { return _scintilla->HasTextStoreLock(); }
		bool MouseWheelZoomEnabled() const noexcept { return _mouseWheelZoomEnabled; }
		void MouseWheelZoomEnabled(bool value) noexcept { _mouseWheelZoomEnabled = value; }
		void SetBackgroundColor(Windows::UI::Color const &color);
		void RestoreViewport(double horizontalOffset, int64_t documentLine, int64_t subLine, double verticalOffset, bool preservePreferredColumn)
		{ RequireLiveControl(); _scintilla->RestoreViewport(horizontalOffset, documentLine, subLine, verticalOffset, preservePreferredColumn); }
		void SetDisplayViewport(int64_t row, double leadingOffset, double verticalOffset)
		{ RequireLiveControl(); _scintilla->SetDisplayViewport(row, leadingOffset, verticalOffset); }
		void SetVerticalViewport(int64_t row, double offset) { RequireLiveControl(); _scintilla->SetVerticalViewport(row, offset); }
		double DisplayVerticalOffset() const noexcept { return _scintilla->DisplayVerticalOffset(); }
		void ScrollBy(double horizontalDelta, double verticalDelta, bool animated)
		{ RequireLiveControl(); _scintilla->ScrollBy(horizontalDelta, verticalDelta, animated); }
		bool IsScrollAnimating() const noexcept { return _scintilla->IsScrollAnimating(); }
		void CancelScrollAnimation() noexcept { _scintilla->CancelScrollAnimation(); }
		event_token ScrollStarted(Windows::Foundation::EventHandler<Windows::Foundation::IInspectable> const &handler)
		{ return _scrollStarted.add(handler); }
		void ScrollStarted(event_token const &token) noexcept { _scrollStarted.remove(token); }
		double DisplayHorizontalOffset() const noexcept { return _scintilla->DisplayHorizontalOffset(); }
		int64_t DisplayFirstVisibleRow() const noexcept { return _scintilla->DisplayFirstVisibleRow(); }
		int64_t ViewportSourceByte();
        WinUIEditor::SourceViewportSpan GetSourceViewport();
        bool SetViewportBetweenSourcePositions(int64_t start, int64_t end, double progress);
        double VerticalScrollProgress();
        double VerticalScrollExtent();
        bool TrySetVerticalScrollProgress(double progress);
		void RevealSourceByte(int64_t position);
		bool IsViewportRestorePending() const noexcept { return _scintilla->IsViewportRestorePending(); }
		Windows::Foundation::Rect GutterBounds();
		bool AutomationPointFromRoot(Windows::Foundation::Point &point) const;
		event_token ViewportGeometryChanged(Windows::Foundation::EventHandler<Windows::Foundation::IInspectable> const &handler)
		{ return _viewportGeometryChanged.add(handler); }
		void ViewportGeometryChanged(event_token const &token) noexcept { _viewportGeometryChanged.remove(token); }
		void PasteText(hstring const &text);
		void SetSyntaxLexer(hstring const &name, array_view<hstring const> keywords,
			array_view<hstring const> propertyNames, array_view<hstring const> propertyValues)
		{ RequireLiveControl(); _scintilla->SetSyntaxLexer(name, keywords, propertyNames, propertyValues); }
		WinUIEditor::EditorSyntaxPauseReason SyntaxHighlightingPauseReason() const noexcept { return _scintilla->SyntaxHighlightingPauseReason(); }
		void FinalizeAfterApartmentClosed() noexcept;
		void AcquireReadLease();
		void ReleaseReadLease() noexcept;
		std::atomic<bool> &InlinePaintHint() noexcept { return _scintilla->InlinePaintHint(); }
		void ResumeInlinePaint() noexcept { _scintilla->ResumeInlinePaint(); }
		[[nodiscard]] auto AcquireLexerChangeLease() { return _scintilla->AcquireLexerChangeLease(); }
		void ReleaseLexerChangeLease() noexcept { _scintilla->ReleaseLexerChangeLease(); }
		std::unique_ptr<::WinUIEditor::EditorStateWriter> CaptureEditorState() { return _scintilla->CaptureEditorState(); }
		void PublishEditorState(::WinUIEditor::EditorState state) { _scintilla->PublishEditorState(std::move(state)); }
		void ReplaceDocumentWithUndo(Scintilla::Internal::Document &replacement, int32_t undoToken);
		void SetLoadedDocument(Scintilla::Internal::Document &replacement);
		void SetDisplayLineMap(std::vector<Scintilla::Internal::DisplayGap> gaps, std::vector<Scintilla::Internal::TintedLineRange> tints);
		void SetDisplayColours(unsigned int line, unsigned int gap, unsigned int hatch);
		void SetDisplayHighlight(int64_t row, int64_t count, unsigned int colour);
		void CaptureReplacementViewport(Scintilla::Internal::ReplacementBounds &bounds) const
		{ _scintilla->CaptureReplacementViewport(bounds); }
		void PublishInlineEdits(Scintilla::Internal::InlineEdits &edits, const Scintilla::Internal::Selection &mappedSelection,
			const Scintilla::Internal::ReplacementBounds &bounds)
		{
			RequireLiveControl();
			_scintilla->PublishInlineEdits(edits, mappedSelection, bounds);
		}
		void PublishPreparedReplacement(Scintilla::Internal::Document &replacement, const char *previousText,
			std::unique_ptr<Scintilla::Internal::IContractionState> contraction, bool leased = false,
			Scintilla::Internal::Selection *mappedSelection = nullptr, Scintilla::Internal::ReplacementBounds const &bounds = {});
		Scintilla::Internal::Selection CopySelectionState() const { return _scintilla->CopySelectionState(); }
		const Scintilla::Internal::Document &LeasedDocument() const;
		Scintilla::Internal::Document &DocumentForSaveSnapshot() const { return _scintilla->DocumentForSaveSnapshot(); }
		std::shared_ptr<::WinUIEditor::NativeDocumentJournal> PrepareJournalReplacement();
		bool IsFinalized() const noexcept { return _uiResourcesFinalized.load(); }
		bool IsDrawingVisible() const noexcept;
		uint64_t DocumentSequence() const noexcept;
		uint64_t DocumentRevision() const noexcept;
		uint64_t SelectionRevision() const noexcept;
		void ResetSelectionSlots(int32_t count)
		{
			RequireLiveControl();
			if (count < 1) throw winrt::hresult_invalid_argument();
			_scintilla->ResetSelectionSlots(static_cast<size_t>(count));
		}
        bool IsSelectionFromScroll() const noexcept;
        uint64_t DocumentAttachmentGeneration() const noexcept;
		Scintilla::Internal::Range AutomationUnitRange(int64_t position, bool word)
		{ return _scintilla->AutomationUnitRange(static_cast<Sci::Position>(position), word); }
		int64_t AutomationCharacterBoundary(int64_t position, int direction)
		{ return _scintilla->AutomationCharacterBoundary(static_cast<Sci::Position>(position), direction); }
		std::wstring AutomationText(int64_t start, int64_t end)
		{ return _scintilla->AutomationText(static_cast<Sci::Position>(start), static_cast<Sci::Position>(end)); }
		std::wstring DecodeDocumentText(std::string_view text) { return _scintilla->DecodeDocumentText(text); }
		Scintilla::Internal::Range AutomationFindText(int64_t start, int64_t end, std::wstring_view text, bool backward, bool ignoreCase)
		{ return _scintilla->AutomationFindText(static_cast<Sci::Position>(start), static_cast<Sci::Position>(end), text, backward, ignoreCase); }
		std::pair<Scintilla::Internal::Range, Sci::Position> FindLiteralSlice(int64_t start, const Scintilla::Internal::LiteralPattern &pattern, int64_t reverseOrigin, bool singleSlice, Scintilla::Internal::LiteralSearch *stream = nullptr)
		{ return _scintilla->FindLiteralSlice(static_cast<Sci::Position>(start), pattern, static_cast<Sci::Position>(reverseOrigin), singleSlice, stream); }
		const Scintilla::Internal::Selection &SelectionForCopy() const noexcept { return _scintilla->sel; }
		std::wstring GetSearchWord(int32_t maxBytes) const { return _scintilla->GetSearchWord(maxBytes); }
		bool AppendCopySeparator(const Scintilla::Internal::SelectionRange &range,
			const Scintilla::Internal::SelectionRange *next)
		{ return _scintilla->AppendCopySeparator(range, next); }
		std::pair<int64_t, int64_t> AutomationVisibleDisplayRows()
		{
			if (!IsDrawingVisible()) return {};
			return _scintilla->AutomationVisibleDisplayRows();
		}
		std::vector<Scintilla::Internal::Range> AutomationVisibleLineRanges()
		{
			if (!IsDrawingVisible()) return {};
			return _scintilla->AutomationVisibleLineRanges();
		}
		std::vector<Scintilla::Internal::PRectangle> AutomationRangeRectangles(int64_t start, int64_t end)
		{
			if (!IsDrawingVisible()) return {};
			auto rectangles = _scintilla->AutomationRangeRectangles(
				static_cast<Sci::Position>(start), static_cast<Sci::Position>(end));
			for (auto &rectangle : rectangles)
				// XAML's UIA adapter adds the window's screen origin to root-relative pixels.
				if (!_wrapper->TransformToRoot(rectangle)) return {};
			return rectangles;
		}
		bool HasJournal() const noexcept;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		void RegisterRegexCancellationForDiagnostics(Windows::Foundation::IAsyncInfo const &operation) {
			if (_diagnosticCancelDuringUnlock) _diagnosticUnlockCancellation = operation;
		}
#endif
		Windows::Foundation::IAsyncAction WaitForTextStoreUnlockAsync();
		void StartJournal(std::shared_ptr<::WinUIEditor::NativeJournalFile> file, uint64_t sequence, bool rotate);
		::WinUIEditor::JournalPrefix AcquireJournalPrefix();
		std::shared_ptr<::WinUIEditor::NativeJournalFile> ActiveJournalFile() const noexcept;
		std::vector<std::shared_ptr<::WinUIEditor::NativeJournalFile>> StopJournal();

		void OnApplyTemplate();
		void OnGotFocus(DUX::RoutedEventArgs const &e);
		void OnLostFocus(DUX::RoutedEventArgs const &e);
		void OnKeyDown(DUX::Input::KeyRoutedEventArgs const &e);
		void OnKeyUp(DUX::Input::KeyRoutedEventArgs const &e);
		void OnPointerPressed(DUX::Input::PointerRoutedEventArgs const &e);
		void OnPointerReleased(DUX::Input::PointerRoutedEventArgs const &e);
		DUX::Automation::Peers::AutomationPeer OnCreateAutomationPeer();

		Scintilla::sptr_t PublicWndProc(Scintilla::Message iMessage, Scintilla::uptr_t wParam, Scintilla::sptr_t lParam);
		int64_t SendMessage(ScintillaMessage const &message, uint64_t wParam, int64_t lParam);

		void StyleSetForeTransparent(int style, Scintilla::Internal::ColourRGBA color);
		void StyleSetBackTransparent(int style, Scintilla::Internal::ColourRGBA color);
		void InvalidateStyleRedraw();
		void StyleClearCustom();
		void SetFoldMarginColorTransparent(bool useSetting, Scintilla::Internal::ColourRGBA back);
		void SetFoldMarginHiColorTransparent(bool useSetting, Scintilla::Internal::ColourRGBA fore);
		void SetCallTipBackgroundColorTransparent(Scintilla::Internal::ColourRGBA color);
		void SetCallTipHoverColor(Scintilla::Internal::ColourRGBA color);

		event_token DpiChanged(Windows::Foundation::EventHandler<double> const &handler);
		void DpiChanged(event_token const &token) noexcept;

		event_token ModificationSummary(WinUIEditor::ModificationSummaryHandler const &handler);
		void ModificationSummary(event_token const &token) noexcept;

		event_token NotifyMessageReceived(Windows::Foundation::EventHandler<int64_t> const &handler);
		void NotifyMessageReceived(event_token const &token) noexcept;
		float DpiScale();

		event<Windows::Foundation::EventHandler<int64_t>> InternalNotifyMessageReceived;

	private:
		void RequireLiveControl() const { if (IsFinalized()) winrt::throw_hresult(RO_E_CLOSED); }
		DUX::FrameworkElement::Loaded_revoker _loadedRevoker{};
		DUX::FrameworkElement::Unloaded_revoker _unloadedRevoker{};
		DUX::UIElement::LosingFocus_revoker _losingFocusRevoker{};
		DUX::UIElement::CharacterReceived_revoker _characterReceivedRevoker{};
		bool _viewportGeometryDirty{ true };
		bool _drawingVisible{ false };
		bool _drawingVisibilityDirty{};
		DUX::FrameworkElement::LayoutUpdated_revoker _layoutUpdatedRevoker{};
		std::vector<std::pair<winrt::weak_ref<DUX::UIElement>, int64_t>> _visibilityCallbacks;
		void ObserveDrawingVisibility();
		void StopObservingDrawingVisibility() noexcept;
		void UpdateVisibleLayoutRetention() noexcept;
		void UpdateDrawingVisibility(bool force = false);
		event<Windows::Foundation::EventHandler<Windows::Foundation::IInspectable>> _viewportGeometryChanged;
		event<Windows::Foundation::EventHandler<Windows::Foundation::IInspectable>> _scrollStarted;
		winrt::apartment_context _owningApartment;
		DWORD _owningThreadId{ ::GetCurrentThreadId() };
		std::atomic<bool> _uiResourcesFinalized{ false };
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		DUX::Controls::MenuFlyout _diagnosticRetainedMenu{ nullptr };
		uint64_t _diagnosticMenuSelection{};
		bool _diagnosticFinalizeDuringUnlock{}, _diagnosticCancelDuringUnlock{};
		Windows::Foundation::IAsyncInfo _diagnosticUnlockCancellation{ nullptr };
		DUX::Controls::Primitives::Popup _diagnosticRetainedPopup{ nullptr };
		std::shared_ptr<::WinUIEditor::AutocompletionWrapper> _diagnosticRetainedCompletion;
		Scintilla::sptr_t ProbePopupSurfaceContracts();
		Windows::Foundation::IAsyncAction ProbeCallTipWorkerReleaseAsync();
		Windows::Foundation::IAsyncAction _diagnosticCallTipReleaseOperation{ nullptr };
		Windows::Foundation::IAsyncAction ProbeAutocompleteCallbackDurationAsync();
		Windows::Foundation::IAsyncAction _diagnosticAutocompleteCallbackOperation{ nullptr };
#endif
		DUD::DispatcherQueue::ShutdownStarting_revoker _shutdownStartingRevoker;
		Windows::UI::Core::CoreWindow::Closed_revoker _coreWindowClosedRevoker;
		void FinalizeUIResources() noexcept;
		bool _hasFcu{ Windows::Foundation::Metadata::ApiInformation::IsApiContractPresent(L"Windows.Foundation.UniversalApiContract", 5) }; // Todo: Make static
		bool _hasXamlRoot{ Windows::Foundation::Metadata::ApiInformation::IsTypePresent(L"Windows.UI.Xaml.XamlRoot") }; // Todo: Make static
		bool _hasIsLoaded{ Windows::Foundation::Metadata::ApiInformation::IsPropertyPresent(L"Windows.UI.Xaml.FrameworkElement", L"IsLoaded") }; // Todo: Make static
		bool _isPointerOver{ false };
		Windows::Graphics::Display::DisplayInformation _displayInformation{ nullptr };
		bool _isLoaded{ false };
		bool _isFocused{ false };
		bool _mouseWheelZoomEnabled{ true };
		WinUIEditor::Editor _editorWrapper{ nullptr };
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		// Retain the existing strict diagnostic probes without using the status
		// adapter in product control/lifecycle or editing paths.
		std::shared_ptr<Scintilla::ScintillaCall> _call{ nullptr };
#endif
		com_ptr<::Scintilla::Internal::ScintillaWinUI> _scintilla{ nullptr };
		float _dpiScale{ 0 };
		event<Windows::Foundation::EventHandler<double>> _dpiChangedEvent;
		event<Windows::Foundation::EventHandler<int64_t>> _notifyMessageReceived;
		event<WinUIEditor::ModificationSummaryHandler> _modificationSummary;
		DUX::FrameworkElement::SizeChanged_revoker _imageTargetSizeChangedRevoker{};
		void ImageTarget_SizeChanged(Windows::Foundation::IInspectable const &sender, DUX::SizeChangedEventArgs const &args);
		DUX::UIElement::PointerMoved_revoker _imageTargetPointerMovedRevoker{};
		void ImageTarget_PointerMoved(Windows::Foundation::IInspectable const &sender, DUX::Input::PointerRoutedEventArgs const &e);
		DUX::UIElement::PointerCaptureLost_revoker _imageTargetPointerCaptureLostRevoker{};
		void ImageTarget_PointerCaptureLost(Windows::Foundation::IInspectable const &sender, DUX::Input::PointerRoutedEventArgs const &e);
		DUX::UIElement::PointerEntered_revoker _imageTargetPointerEnteredRevoker{};
		void ImageTarget_PointerEntered(Windows::Foundation::IInspectable const &sender, DUX::Input::PointerRoutedEventArgs const &e);
		DUX::UIElement::PointerExited_revoker _imageTargetPointerExitedRevoker{};
		void ImageTarget_PointerExited(Windows::Foundation::IInspectable const &sender, DUX::Input::PointerRoutedEventArgs const &e);
		DUX::UIElement::PointerWheelChanged_revoker _imageTargetPointerWheelChangedRevoker{};
		void ImageTarget_PointerWheelChanged(Windows::Foundation::IInspectable const &sender, DUX::Input::PointerRoutedEventArgs const &e);
		DUX::UIElement::DragEnter_revoker _imageTargetDragEnterRevoker{};
		void ImageTarget_DragEnter(Windows::Foundation::IInspectable const &sender, DUX::DragEventArgs const &e);
		DUX::UIElement::DragOver_revoker _imageTargetDragOverRevoker{};
		void ImageTarget_DragOver(Windows::Foundation::IInspectable const &sender, DUX::DragEventArgs const &e);
		DUX::UIElement::DragLeave_revoker _imageTargetDragLeaveRevoker{};
		void ImageTarget_DragLeave(Windows::Foundation::IInspectable const &sender, DUX::DragEventArgs const &e);
		DUX::UIElement::Drop_revoker _imageTargetDropRevoker{};
		winrt::fire_and_forget ImageTarget_Drop(Windows::Foundation::IInspectable sender, DUX::DragEventArgs e);
		DUX::UIElement::DragStarting_revoker _imageTargetDragStartingRevoker{};
		void ImageTarget_DragStarting(DUX::UIElement const &sender, DUX::DragStartingEventArgs const &e);
		DUX::UIElement::ContextRequested_revoker _imageTargetContextRequestedRevoker{};
		void ImageTarget_ContextRequested(DUX::UIElement const &sender, DUX::Input::ContextRequestedEventArgs const &e);
		void ContextMenuItem_Click(Windows::Foundation::IInspectable const &sender, DUX::RoutedEventArgs const &e);
		DUXC::Primitives::ScrollBar::Scroll_revoker _horizontalScrollBarScrollRevoker{};
		void HorizontalScrollBar_Scroll(Windows::Foundation::IInspectable const &sender, DUX::Controls::Primitives::ScrollEventArgs const &e);
		DUXC::Primitives::ScrollBar::Scroll_revoker _verticalScrollBarScrollRevoker{};
		void VerticalScrollBar_Scroll(Windows::Foundation::IInspectable const &sender, DUX::Controls::Primitives::ScrollEventArgs const &e);
		void EditorBaseControl_CharacterReceived(DUX::UIElement const &sender, DUX::Input::CharacterReceivedRoutedEventArgs const &args);
		void OnLoaded(Windows::Foundation::IInspectable const &sender, DUX::RoutedEventArgs const &args);
		void OnUnloaded(Windows::Foundation::IInspectable const &sender, DUX::RoutedEventArgs const &args);
		void OnLosingFocus(Windows::Foundation::IInspectable const &sender, DUX::Input::LosingFocusEventArgs const &args);
		bool IsLoadedCompat() const;
		DUX::XamlRoot::Changed_revoker _xamlRootChangedRevoker{};
		void XamlRoot_Changed(DUX::XamlRoot const &sender, DUX::XamlRootChangedEventArgs const &args);
		void UpdateDpi(float dpiScale);
		void UpdateSurfaceSize(Windows::Foundation::Size size);
		void AddContextMenuItems(DUX::Controls::MenuFlyout const &menu);
		bool ShowContextMenu(DUX::UIElement const &targetElement, Windows::Foundation::Point const &point);
		bool ShowContextMenuAtCurrentPosition();
		winrt::com_ptr<::IVirtualSurfaceImageSourceNative> _vsisNative;
		std::shared_ptr<::WinUIEditor::MainWrapper> _wrapper{ nullptr };
		static LRESULT WndProc(Windows::Foundation::IInspectable const &, UINT msg, WPARAM wParam, LPARAM lParam);
		Windows::Graphics::Display::DisplayInformation::DpiChanged_revoker _dpiChangedRevoker{};
		void DisplayInformation_DpiChanged(Windows::Graphics::Display::DisplayInformation const &sender, Windows::Foundation::IInspectable const &args);
		Windows::UI::Xaml::Application::Suspending_revoker _suspendingRevoker{};
		void Application_Suspending(Windows::Foundation::IInspectable const &sender, Windows::ApplicationModel::SuspendingEventArgs const &args);
		void LoadLocalizedContextMenuResources();
		bool _localizedContextMenuResourcesLoaded{ false };
		winrt::hstring _textCommandLabelUndo;
		winrt::hstring _textCommandLabelRedo;
		winrt::hstring _textCommandLabelCut;
		winrt::hstring _textCommandLabelCopy;
		winrt::hstring _textCommandLabelPaste;
		winrt::hstring _textCommandLabelSelectAll;
		winrt::hstring _textCommandLabelDelete;
	};
}

namespace winrt::WinUIEditor::factory_implementation
{
	struct EditorBaseControl : EditorBaseControlT<EditorBaseControl, implementation::EditorBaseControl>
	{
	};
}
