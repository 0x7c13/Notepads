// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

// Hand-written WinRT APIs included inside the generated Editor runtimeclass.
		Boolean CanPrepareDiff(UInt64 savedByteLength, UInt64 savedLines);
		Windows.Foundation.IAsyncOperation<EditorDiffResult> CompareAsync(Editor other);
		void ApplyDiffPresentation(EditorDiffResult result, Boolean oldSide);
		void SetDiffColours(Int32 line, Int32 inlineColour, Int32 gap, Int32 gapHatch);
		void SetDiffHighlight(Int64 row, Int64 count, Int32 colour);
		void DetachDocument();
		// Installs a complete compiled lexer configuration; optional OOM pauses coloring.
		void SetLexerLanguage(String name, String[] keywords, String[] propertyNames, String[] propertyValues);
		EditorSyntaxPauseReason SyntaxHighlightingPauseReason { get; };
		// Counted plain-text insertion using the native selection/paste rules.
		void PasteText(String text);
		// Canonical UTF-8 with CR line endings; the stream remains caller-owned.
		Windows.Foundation.IAsyncActionWithProgress<UInt64> LoadUtf8Async(Windows.Storage.Streams.IInputStream stream, UInt64 byteLength, Boolean preserveUndo);
		Windows.Storage.Streams.IBuffer ReadUtf8Range(Int64 offset, Int32 maxBytes);
		EditorUtf8Reader AcquireUtf8Reader();
		EditorStateReader AcquireStateReader();
		Windows.Foundation.IAsyncAction RestoreStateAsync(Windows.Storage.Streams.IInputStream stream, UInt64 byteLength, String sha256);
		UInt64 DocumentSequence { get; };
		UInt64 DocumentRevision { get; };
		UInt64 SelectionRevision { get; };
		Windows.Foundation.IAsyncOperation<EditorSearchResult> FindRegexAsync(String pattern, Boolean matchCase, Int64 origin, Boolean previous, Boolean wrap, Int64 excludedEmpty);
		// NotFound.Start is the next UTF-8 candidate position, or Length at EOF.
		EditorSearchResult FindLiteralSlice(String pattern, Boolean matchCase, Boolean wholeWord, Int64 start);
		Windows.Foundation.IAsyncOperation<EditorSearchResult> ReplaceRegexAsync(String pattern, Boolean matchCase, String replacement, Int64 origin, Boolean previous, Boolean replaceAll);
		void StartJournal(String localPath, UInt64 baselineSequence);
		Windows.Foundation.IAsyncAction StartJournalFromCheckpointAsync(String localPath, EditorJournalCheckpoint checkpoint);
		Windows.Foundation.IAsyncAction RotateJournalAsync(String localPath, UInt64 expectedSequence);
		EditorJournalCheckpoint AcquireJournalCheckpoint();
		Windows.Foundation.IAsyncAction StopJournalAsync();
		// The active journal's writer failed; rotate to a fresh baseline to resume recovery.
		Boolean JournalFaulted { get; };
		Windows.Foundation.IAsyncActionWithProgress<UInt64> RestoreUtf8Async(Windows.Storage.Streams.IInputStream baselineStream, UInt64 baselineLength, EditorJournalCheckpoint checkpoint);
		// Adds a container action to the same undo group as the publication. At least one document must contain text.
		Windows.Foundation.IAsyncActionWithProgress<UInt64> LoadUtf8WithUndoTokenAsync(Windows.Storage.Streams.IInputStream stream, UInt64 byteLength, Int32 undoToken);
		// Single replacement may skip a previously visited empty boundary; -1 excludes none.
		Windows.Foundation.IAsyncOperation<EditorSearchResult> ReplaceRegexWithEmptyExclusionAsync(String pattern, Boolean matchCase, String replacement, Int64 origin, Boolean previous, Boolean replaceAll, Int64 excludedEmpty);
		// -1 searches forward. Backward slices keep their initial match end limit.
		EditorSearchResult FindDirectionalSlice(String pattern, Boolean matchCase, Boolean wholeWord, Int64 start, Int64 reverseOrigin);
		Windows.Foundation.IAsyncOperation<EditorSearchResult> ReplaceAllLiteralAsync(String pattern, Boolean matchCase, Boolean wholeWord, String replacement);
		Windows.Foundation.IAsyncOperation<IEditorSelectionCopy> CreateSelectionCopyAsync();
		Windows.Foundation.IAsyncOperation<IEditorLiteralSearch> CreateLiteralSearchAsync(String pattern, Boolean matchCase, Boolean wholeWord, Boolean previous);
		String GetSearchWord(Int32 maxBytes);
		IEditorLiteralSearch CreateLiteralSearch(String pattern, Boolean matchCase, Boolean wholeWord, Boolean previous);
