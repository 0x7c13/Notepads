// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

// Hand-written state included in the private section of Editor.
		struct TextLoadState
		{
			enum class Kind { DocumentReplacement, JournalPreparation };
			Kind kind{Kind::DocumentReplacement};
			std::atomic<bool> canceled{ false };
		};
		std::shared_ptr<TextLoadState> _textLoadState;
		bool DocumentReplacementPending() const noexcept
		{
			return _textLoadState && !_textLoadState->canceled.load() &&
				_textLoadState->kind == TextLoadState::Kind::DocumentReplacement;
		}
		hstring _literalText;
		std::optional<Scintilla::Internal::LiteralPattern> _literalPattern;
		std::shared_ptr<::WinUIEditor::RegexJob> _regexJob;
		Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> RunRegexOperationAsync(::WinUIEditor::RegexRequest request, std::shared_ptr<::WinUIEditor::RegexJob> job);
		Windows::Foundation::IAsyncActionWithProgress<uint64_t> StartUtf8LoadAsync(Windows::Storage::Streams::IInputStream stream, uint64_t byteLength, bool preserveUndo, int32_t undoToken);
		Windows::Foundation::IAsyncActionWithProgress<uint64_t> LoadUtf8OperationAsync(Windows::Storage::Streams::IInputStream stream, uint64_t byteLength, bool preserveUndo, std::shared_ptr<TextLoadState> state, WinUIEditor::EditorJournalCheckpoint checkpoint = nullptr, int32_t undoToken = 0);
		Windows::Foundation::IAsyncAction PrepareJournalOperationAsync(hstring localPath, WinUIEditor::EditorJournalCheckpoint checkpoint, uint64_t expectedSequence, bool rotate, std::shared_ptr<TextLoadState> state);
