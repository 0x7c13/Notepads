// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

// Hand-written declarations included inside the generated Editor class.
// Keep these APIs independent of the Scintilla interface generator.
		com_ptr<EditorBaseControl> GetLiveEditor() const;
		bool CanPrepareDiff(uint64_t savedByteLength, uint64_t savedLines);
		Windows::Foundation::IAsyncOperation<WinUIEditor::EditorDiffResult> CompareAsync(WinUIEditor::Editor other);
		Windows::Foundation::IAsyncOperation<WinUIEditor::EditorDiffResult> RunDiffAsync(WinUIEditor::Editor other, std::shared_ptr<::WinUIEditor::DiffJob> job);
		void ApplyDiffPresentation(WinUIEditor::EditorDiffResult const &result, bool oldSide);
		void SetDiffColours(int32_t line, int32_t inlineColour, int32_t gap, int32_t gapHatch);
		void SetDiffHighlight(int64_t row, int64_t count, int32_t colour);
		void DetachDocument();
		void SetLexerLanguage(hstring const &name, array_view<hstring const> keywords,
			array_view<hstring const> propertyNames, array_view<hstring const> propertyValues);
		WinUIEditor::EditorSyntaxPauseReason SyntaxHighlightingPauseReason();
		void PasteText(hstring const &text);
		Windows::Foundation::IAsyncActionWithProgress<uint64_t> LoadUtf8Async(Windows::Storage::Streams::IInputStream stream, uint64_t byteLength, bool preserveUndo);
		Windows::Foundation::IAsyncActionWithProgress<uint64_t> LoadUtf8WithUndoTokenAsync(Windows::Storage::Streams::IInputStream stream, uint64_t byteLength, int32_t undoToken);
		Windows::Storage::Streams::IBuffer ReadUtf8Range(int64_t offset, int32_t maxBytes);
		WinUIEditor::EditorUtf8Reader AcquireUtf8Reader(bool forSave = false);
		WinUIEditor::EditorStateReader AcquireStateReader();
		Windows::Foundation::IAsyncAction RestoreStateAsync(Windows::Storage::Streams::IInputStream stream, uint64_t byteLength, hstring sha256);
		Windows::Foundation::IAsyncAction RestoreStateOperationAsync(Windows::Storage::Streams::IInputStream stream,
			uint64_t byteLength, hstring sha256, std::shared_ptr<std::atomic<bool>> canceled);
		uint64_t DocumentSequence();
		uint64_t DocumentRevision();
		uint64_t SelectionRevision();
		// Internal UIA navigation helper; deliberately absent from the WinRT ABI.
		Scintilla::Internal::Range AutomationUnitRange(int64_t position, bool word);
		int64_t AutomationCharacterBoundary(int64_t position, int direction);
		hstring AutomationText(int64_t start, int64_t end);
		hstring DecodeDocumentText(std::string_view text);
		Scintilla::Internal::Range AutomationFindText(int64_t start, int64_t end, hstring const &text, bool backward, bool ignoreCase);
		std::vector<Scintilla::Internal::PRectangle> AutomationRangeRectangles(int64_t start, int64_t end);
		Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> FindRegexAsync(hstring pattern, bool matchCase, int64_t origin, bool previous, bool wrap, int64_t excludedEmpty);
		WinUIEditor::EditorSearchResult FindLiteralSlice(hstring const &pattern, bool matchCase, bool wholeWord, int64_t start);
		Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> ReplaceRegexAsync(hstring pattern, bool matchCase, hstring replacement, int64_t origin, bool previous, bool replaceAll);
		void StartJournal(hstring const &localPath, uint64_t baselineSequence);
		Windows::Foundation::IAsyncAction StartJournalFromCheckpointAsync(hstring localPath, WinUIEditor::EditorJournalCheckpoint checkpoint);
		Windows::Foundation::IAsyncAction RotateJournalAsync(hstring localPath, uint64_t expectedSequence);
		WinUIEditor::EditorJournalCheckpoint AcquireJournalCheckpoint();
		Windows::Foundation::IAsyncAction StopJournalAsync();
		bool JournalFaulted();
		Windows::Foundation::IAsyncActionWithProgress<uint64_t> RestoreUtf8Async(Windows::Storage::Streams::IInputStream baselineStream, uint64_t baselineLength, WinUIEditor::EditorJournalCheckpoint checkpoint);
		Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> ReplaceRegexWithEmptyExclusionAsync(hstring pattern, bool matchCase, hstring replacement, int64_t origin, bool previous, bool replaceAll, int64_t excludedEmpty);
		WinUIEditor::EditorSearchResult FindDirectionalSlice(hstring const &pattern, bool matchCase, bool wholeWord, int64_t start, int64_t reverseOrigin);
		WinUIEditor::EditorSearchResult FindPreparedLiteralSlice(hstring const &pattern, bool matchCase, bool wholeWord, int64_t start, int64_t reverseOrigin, bool enumerate);
		Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> ReplaceAllLiteralAsync(hstring const &pattern, bool matchCase, bool wholeWord, hstring const &replacement);
		Windows::Foundation::IAsyncOperation<WinUIEditor::IEditorSelectionCopy> CreateSelectionCopyAsync();
		Windows::Foundation::IAsyncOperation<WinUIEditor::IEditorLiteralSearch> CreateLiteralSearchAsync(hstring pattern, bool matchCase, bool wholeWord, bool previous);
		hstring GetSearchWord(int32_t maxBytes);
		WinUIEditor::IEditorLiteralSearch CreateLiteralSearch(hstring const &pattern, bool matchCase, bool wholeWord, bool previous);
