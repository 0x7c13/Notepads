// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include "pch.h"
#include "EditorBaseControl.h"
#include "EditorWrapper.h"
#include "EditorUtf8Reader.h"
#include "EditorJournalCheckpoint.h"
#include "NativeRegex.h"
#include "UniConversion.h"
#include <chrono>
#include <cstring>
#include <exception>

namespace winrt::WinUIEditor::implementation
{
	com_ptr<EditorBaseControl> Editor::GetLiveEditor() const
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized()) winrt::throw_hresult(RO_E_CLOSED);
		return view;
	}
	hstring Editor::GetSearchWord(int32_t maxBytes)
	{
		auto view = GetLiveEditor();
		if (!view->Dispatcher().HasThreadAccess()) winrt::throw_hresult(RPC_E_WRONG_THREAD);
		return hstring(view->GetSearchWord(maxBytes));
	}

	int64_t Editor::AutomationCharacterBoundary(int64_t position, int direction)
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized()) winrt::throw_hresult(RO_E_CLOSED);
		if (!view->Dispatcher().HasThreadAccess()) winrt::throw_hresult(RPC_E_WRONG_THREAD);
		return view->AutomationCharacterBoundary(std::clamp(position, int64_t{0}, Length()), direction);
	}

	hstring Editor::AutomationText(int64_t start, int64_t end)
	{
		auto view = GetLiveEditor();
		if (!view->Dispatcher().HasThreadAccess()) winrt::throw_hresult(RPC_E_WRONG_THREAD);
		const auto length = Length();
		start = std::clamp(start, int64_t{0}, length);
		end = std::clamp(end, start, length);
		return hstring(view->AutomationText(start, end));
	}

	hstring Editor::DecodeDocumentText(std::string_view text)
	{
		auto view = GetLiveEditor();
		if (!view->Dispatcher().HasThreadAccess()) winrt::throw_hresult(RPC_E_WRONG_THREAD);
		return hstring(view->DecodeDocumentText(text));
	}

	std::vector<Scintilla::Internal::PRectangle> Editor::AutomationRangeRectangles(int64_t start, int64_t end)
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized())
			winrt::throw_hresult(RO_E_CLOSED);
		if (!view->Dispatcher().HasThreadAccess())
			winrt::throw_hresult(RPC_E_WRONG_THREAD);
		return view->AutomationRangeRectangles(start, end);
	}

	Scintilla::Internal::Range Editor::AutomationUnitRange(int64_t position, bool word)
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized())
			winrt::throw_hresult(RO_E_CLOSED);
		if (!view->Dispatcher().HasThreadAccess())
			winrt::throw_hresult(RPC_E_WRONG_THREAD);
		return view->AutomationUnitRange(position, word);
	}

	Scintilla::Internal::Range Editor::AutomationFindText(int64_t start, int64_t end, hstring const &text, bool backward, bool ignoreCase)
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized())
			winrt::throw_hresult(RO_E_CLOSED);
		if (!view->Dispatcher().HasThreadAccess())
			winrt::throw_hresult(RPC_E_WRONG_THREAD);
		// Clamp in the WinRT API's 64-bit UTF-8 byte space before narrowing to
		// Sci::Position on x86. The text-store GetTextLength counts UTF-16 instead.
		const auto length = Length();
		start = std::clamp(start, int64_t{0}, length);
		end = std::clamp(end, start, length);
		return view->AutomationFindText(start, end, text, backward, ignoreCase);
	}

	struct SelectionCopySession : implements<SelectionCopySession, WinUIEditor::IEditorSelectionCopy, Windows::Foundation::IClosable>
	{
		using Range = Scintilla::Internal::SelectionRange;
		const DWORD thread = GetCurrentThreadId();
		weak_ref<EditorBaseControl> owner;
		const uint64_t revision, attachment, selection;
		const size_t count;
		const Scintilla::Internal::Selection::SelTypes mode;
		size_t offset = 0;
		bool reverse = false;
		std::vector<Range> sorted;

		explicit SelectionCopySession(com_ptr<EditorBaseControl> const &view) :
			owner(view->get_weak()), revision(view->DocumentRevision()), attachment(view->DocumentAttachmentGeneration()),
			selection(view->SelectionRevision()), count(view->SelectionForCopy().Count()),
			mode(view->SelectionForCopy().selType) {}

		bool Current(com_ptr<EditorBaseControl> const &view) const noexcept
		{
			return view && !view->IsFinalized() && view->DocumentRevision() == revision &&
				view->DocumentAttachmentGeneration() == attachment && view->SelectionRevision() == selection &&
				view->SelectionForCopy().Count() == count && view->SelectionForCopy().selType == mode;
		}

		com_array<WinUIEditor::EditorCopyRange> Next()
		{
			if (thread != GetCurrentThreadId()) throw_hresult(RPC_E_WRONG_THREAD);
			auto view = owner.get();
			if (!Current(view)) return {};
			auto at = [&](size_t i) -> const Range & {
				if (!sorted.empty()) return sorted[i];
				return view->SelectionForCopy().Range(reverse ? count - i - 1 : i);
			};
			// Layout can be expensive. Only resolve the rows in the current page,
			// looking one range ahead even across a page boundary for bidi islands.
			WinUIEditor::EditorCopyRange page[32];
			size_t used = 0;
			const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(3);
			while (offset < count && used < std::size(page)) {
				const auto &range = at(offset);
				const bool separate = view->AppendCopySeparator(range, offset + 1 < count ? &at(offset + 1) : nullptr);
				page[used++] = { range.Start().Position(), range.End().Position(), separate };
				++offset;
				if (std::chrono::steady_clock::now() >= deadline) break;
			}
			return com_array<WinUIEditor::EditorCopyRange>(page, page + used);
		}

		void Close()
		{
			if (thread != GetCurrentThreadId()) throw_hresult(RPC_E_WRONG_THREAD);
			owner = nullptr;
			std::vector<Range>().swap(sorted);
		}
	};

	Windows::Foundation::IAsyncOperation<WinUIEditor::IEditorSelectionCopy> Editor::CreateSelectionCopyAsync()
	{
		auto view = GetLiveEditor();
		if (!view->Dispatcher().HasThreadAccess()) throw_hresult(RPC_E_WRONG_THREAD);
		auto session = make_self<SelectionCopySession>(view);
		const auto &ranges = view->SelectionForCopy();
		if (ranges.selType == Scintilla::Internal::Selection::SelTypes::rectangle && session->count > 1) {
			// Rectangles dragged in either direction normally need no allocation
			// or sorting. Check order without computing any display positions.
			session->reverse = ranges.Range(session->count - 1) < ranges.Range(0);
			for (size_t i = 1; i < session->count; ++i) {
				if (i % 32768 == 0) {
					co_await resume_foreground(view->Dispatcher());
					if (!session->Current(view)) co_return nullptr;
				}
				if (session->reverse ? ranges.Range(i - 1) < ranges.Range(i) : ranges.Range(i) < ranges.Range(i - 1)) {
					// Disjoint bidi ranges can arrive out of logical order. Snapshot
					// just this case in chunks, then match clipboard order off-thread.
					session->sorted.reserve(session->count);
					for (size_t j = 0; j < session->count; ++j) {
						if (j && j % 8192 == 0) {
							co_await resume_foreground(view->Dispatcher());
							if (!session->Current(view)) co_return nullptr;
						}
						session->sorted.push_back(ranges.Range(j));
					}
					if (session->count > 256) {
						auto dispatcher = view->Dispatcher();
						view = nullptr;
						co_await resume_background();
						std::sort(session->sorted.begin(), session->sorted.end());
						co_await resume_foreground(dispatcher);
						if (!session->Current(session->owner.get())) co_return nullptr;
					} else {
						std::sort(session->sorted.begin(), session->sorted.end());
					}
					break;
				}
			}
		}
		co_return session.as<WinUIEditor::IEditorSelectionCopy>();
	}

	static WinUIEditor::EditorSearchResult LiteralResult(com_ptr<EditorBaseControl> const &view,
		const Scintilla::Internal::Range &range, Sci::Position next)
	{
		auto result = ::WinUIEditor::StatusResult(range.start < 0 ? WinUIEditor::EditorSearchStatus::NotFound : WinUIEditor::EditorSearchStatus::Found);
		result.Start = range.start < 0 ? next : range.start;
		result.End = range.end;
		result.Revision = view->DocumentRevision();
		result.SelectionRevision = view->SelectionRevision();
		return result;
	}

	// A suspended Find All and a concurrent Find Next must never share a cursor.
	struct LiteralSearchSession : implements<LiteralSearchSession, WinUIEditor::IEditorLiteralSearch, Windows::Foundation::IClosable>
	{
		const DWORD thread = GetCurrentThreadId();
		weak_ref<EditorBaseControl> owner;
		const uint64_t revision, attachment;
		const int64_t length;
		const bool previous;
		int64_t expected = -1, origin = -1;
		std::optional<Scintilla::Internal::LiteralSearch> search;

		LiteralSearchSession(com_ptr<EditorBaseControl> const &view, int64_t size, bool reverse) :
			owner(view->get_weak()), revision(view->DocumentRevision()), attachment(view->DocumentAttachmentGeneration()),
			length(size), previous(reverse) {}

		void Prepare(hstring const &pattern, bool matchCase, bool wholeWord)
		{
			const auto flags = (matchCase ? Scintilla::FindOption::MatchCase : Scintilla::FindOption::None) |
				(wholeWord ? Scintilla::FindOption::WholeWord : Scintilla::FindOption::None);
			if (pattern.size() > ::WinUIEditor::MaximumLiteralInput) return;
			Scintilla::Internal::CaseFolderUnicode folder;
			try {
				search.emplace(to_string(pattern), flags, folder, previous);
			} catch (std::bad_alloc const &) {
				// Next reports the same resource limit as the position-based API.
			}
		}

		WinUIEditor::EditorSearchResult Next(int64_t start, bool singleSlice)
		{
			if (thread != GetCurrentThreadId()) throw_hresult(RPC_E_WRONG_THREAD);
			auto view = owner.get();
			if (!view || view->IsFinalized()) throw_hresult(RO_E_CLOSED);
			if (view->DocumentRevision() != revision || view->DocumentAttachmentGeneration() != attachment ||
				view->PublicWndProc(Scintilla::Message::GetCodePage, 0, 0) != Scintilla::CpUtf8)
				return ::WinUIEditor::StatusResult(WinUIEditor::EditorSearchStatus::Stale);
			if (!search) return ::WinUIEditor::StatusResult(WinUIEditor::EditorSearchStatus::ResourceLimit);
			if (start < 0 || start > length) throw hresult_invalid_argument();
			if (previous && start != expected) origin = start;
			const auto [range, next] = view->FindLiteralSlice(start, search->pattern, origin, singleSlice, &*search);
			expected = range.start < 0 ? next : -1;
			return LiteralResult(view, range, next);
		}

		void Close()
		{
			if (thread != GetCurrentThreadId()) throw_hresult(RPC_E_WRONG_THREAD);
			search.reset();
			owner = nullptr;
		}
	};

	static constexpr size_t MaxSynchronousLiteral = 32768;

	static auto StartLiteralSearch(Editor &editor, bool previous)
	{
		auto view = editor.GetLiveEditor();
		if (!view->Dispatcher().HasThreadAccess()) throw_hresult(RPC_E_WRONG_THREAD);
		if (editor.CodePage() != Scintilla::CpUtf8) throw hresult_invalid_argument();
		return make_self<LiteralSearchSession>(view, editor.Length(), previous);
	}

	WinUIEditor::IEditorLiteralSearch Editor::CreateLiteralSearch(hstring const &pattern, bool matchCase, bool wholeWord, bool previous)
	{
		// Short patterns already prepare on the caller. Avoid projecting an
		// immediately completed WinRT operation for every Find Next.
		if (pattern.size() > MaxSynchronousLiteral) throw hresult_invalid_argument();
		auto session = StartLiteralSearch(*this, previous);
		session->Prepare(pattern, matchCase, wholeWord);
		return session.as<WinUIEditor::IEditorLiteralSearch>();
	}

	Windows::Foundation::IAsyncOperation<WinUIEditor::IEditorLiteralSearch> Editor::CreateLiteralSearchAsync(hstring pattern, bool matchCase, bool wholeWord, bool previous)
	{
		auto session = StartLiteralSearch(*this, previous);
		// Only immutable query data is prepared off-thread. The weak owner
		// and document versions are checked on the UI thread in Next.
		if (pattern.size() > MaxSynchronousLiteral && pattern.size() <= ::WinUIEditor::MaximumLiteralInput) {
			auto cancellation = co_await get_cancellation_token();
			co_await resume_background();
			if (cancellation()) throw hresult_canceled();
		}
		session->Prepare(pattern, matchCase, wholeWord);
		co_return session.as<WinUIEditor::IEditorLiteralSearch>();
	}

	WinUIEditor::EditorSearchResult Editor::FindLiteralSlice(hstring const &pattern, bool matchCase, bool wholeWord, int64_t start)
	{
		// Find All must yield after its first bounded scan so that a
		// pending query can be edited or canceled before enumeration continues.
		return FindPreparedLiteralSlice(pattern, matchCase, wholeWord, start, -1, true);
	}

	WinUIEditor::EditorSearchResult Editor::FindDirectionalSlice(hstring const &pattern, bool matchCase, bool wholeWord, int64_t start, int64_t reverseOrigin)
	{
		return FindPreparedLiteralSlice(pattern, matchCase, wholeWord, start, reverseOrigin, false);
	}

	WinUIEditor::EditorSearchResult Editor::FindPreparedLiteralSlice(hstring const &pattern, bool matchCase, bool wholeWord, int64_t start, int64_t reverseOrigin, bool enumerate)
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized()) throw_hresult(RO_E_CLOSED);
		if (!view->Dispatcher().HasThreadAccess()) throw_hresult(RPC_E_WRONG_THREAD);
		if (CodePage() != Scintilla::CpUtf8 || start < 0 || start > Length() ||
			(reverseOrigin != -1 && (reverseOrigin < start || reverseOrigin > Length()))) throw hresult_invalid_argument();
		const auto flags = (matchCase ? Scintilla::FindOption::MatchCase : Scintilla::FindOption::None) |
			(wholeWord ? Scintilla::FindOption::WholeWord : Scintilla::FindOption::None);
		if (!_literalPattern || _literalPattern->flags != flags || _literalText != pattern)
		{
			if (pattern.size() > ::WinUIEditor::MaximumLiteralInput)
				return ::WinUIEditor::StatusResult(WinUIEditor::EditorSearchStatus::ResourceLimit);
			Scintilla::Internal::CaseFolderUnicode folder;
			try {
				_literalPattern.emplace(to_string(pattern), flags, folder);
				_literalText = pattern;
			} catch (std::bad_alloc const &) {
				_literalPattern.reset();
				_literalText.clear();
				return ::WinUIEditor::StatusResult(WinUIEditor::EditorSearchStatus::ResourceLimit);
			}
		}
		const auto [range, next] = view->FindLiteralSlice(start, *_literalPattern, reverseOrigin, enumerate && start == 0);
		// A hit completes Find Next, but Find All resumes at its end.
		// Keep the prepared query across hits, including in the last slice.
		if (range.start >= 0 ? (!enumerate || range.end == Length()) : next == (reverseOrigin >= 0 ? 0 : Length()))
		{
			_literalPattern.reset();
			_literalText.clear();
		}
		return LiteralResult(view, range, next);
	}

	Windows::Storage::Streams::IBuffer Editor::ReadUtf8Range(int64_t offset, int32_t maxBytes)
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized())
			winrt::throw_hresult(RO_E_CLOSED);
		if (!view->Dispatcher().HasThreadAccess())
			winrt::throw_hresult(RPC_E_WRONG_THREAD);
		const auto length = Length();
		if (CodePage() != Scintilla::CpUtf8)
			throw hresult_invalid_argument();
		if (maxBytes < Scintilla::Internal::UTF8MaxBytes || offset < 0 || offset > length)
			throw hresult_invalid_argument();
		auto continuation = [&](int64_t position)
		{
			return Scintilla::Internal::UTF8IsTrailByte(static_cast<unsigned char>(GetCharAt(position)));
		};
		if (offset != length && continuation(offset))
			throw hresult_invalid_argument();
		auto end = offset + std::min(length - offset, static_cast<int64_t>(maxBytes));
		while (end < length && end > offset && continuation(end))
			--end;
		const auto count = static_cast<uint32_t>(end - offset);
		Windows::Storage::Streams::Buffer buffer{count};
		if (count)
		{
			Scintilla::TextRangeFull range{{offset, end}, reinterpret_cast<char *>(buffer.data())};
			// SCI_GETTEXTRANGEFULL appends a NUL, so copy from its counted
			// document range directly rather than overrunning the owned buffer.
			std::vector<char> bytes(static_cast<size_t>(count) + 1);
			range.lpstrText = bytes.data();
			view->PublicWndProc(Scintilla::Message::GetTextRangeFull, 0, reinterpret_cast<Scintilla::sptr_t>(&range));
			memcpy(buffer.data(), bytes.data(), count);
		}
		buffer.Length(count);
		return buffer;
	}

	WinUIEditor::EditorUtf8Reader Editor::AcquireUtf8Reader(bool forSave)
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized())
			winrt::throw_hresult(RO_E_CLOSED);
		if (!view->Dispatcher().HasThreadAccess())
			winrt::throw_hresult(RPC_E_WRONG_THREAD);
		if (_textLoadState && !_textLoadState->canceled.load())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		if (CodePage() != Scintilla::CpUtf8)
			throw hresult_invalid_argument();
		return make<implementation::EditorUtf8Reader>(*this, view, forSave);
	}

	Windows::Foundation::IAsyncActionWithProgress<uint64_t> Editor::LoadUtf8Async(
		Windows::Storage::Streams::IInputStream stream, uint64_t byteLength, bool preserveUndo)
	{
		return StartUtf8LoadAsync(std::move(stream), byteLength, preserveUndo, 0);
	}

	Windows::Foundation::IAsyncActionWithProgress<uint64_t> Editor::LoadUtf8WithUndoTokenAsync(
		Windows::Storage::Streams::IInputStream stream, uint64_t byteLength, int32_t undoToken)
	{
		if (undoToken <= 0) throw hresult_invalid_argument();
		return StartUtf8LoadAsync(std::move(stream), byteLength, true, undoToken);
	}

	Windows::Foundation::IAsyncActionWithProgress<uint64_t> Editor::StartUtf8LoadAsync(
		Windows::Storage::Streams::IInputStream stream, uint64_t byteLength, bool preserveUndo, int32_t undoToken)
	{
		auto lifetime = get_strong();
		auto view = _editor.get();
		if (!view || view->IsFinalized())
			winrt::throw_hresult(RO_E_CLOSED);
		if (!view->Dispatcher().HasThreadAccess())
			winrt::throw_hresult(RPC_E_WRONG_THREAD);
		if (!stream || byteLength > INT32_MAX)
			throw hresult_invalid_argument();
		if (preserveUndo && CodePage() != Scintilla::CpUtf8)
			throw hresult_invalid_argument();
		if (_textLoadState && !_textLoadState->canceled.load())
			winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
		auto state = std::make_shared<TextLoadState>();
		auto cancellation = co_await get_cancellation_token();
		auto progress = co_await get_progress_token();
		cancellation.callback([state]() noexcept { state->canceled.store(true); });
		cancellation.enable_propagation(false);
		auto operation = LoadUtf8OperationAsync(std::move(stream), byteLength, preserveUndo, std::move(state), nullptr, undoToken);
		operation.Progress([progress](auto const &, uint64_t consumed) { progress(consumed); });
		co_await operation;
	}

	Windows::Foundation::IAsyncActionWithProgress<uint64_t> Editor::LoadUtf8OperationAsync(Windows::Storage::Streams::IInputStream stream,
		uint64_t byteLength, bool preserveUndo, std::shared_ptr<TextLoadState> state, WinUIEditor::EditorJournalCheckpoint checkpoint, int32_t undoToken)
	{
		auto lifetime = get_strong();
		auto view = _editor.get();
		if (!view || view->IsFinalized())
			throw_hresult(RO_E_CLOSED);
		struct LoadingState
		{
			std::shared_ptr<TextLoadState> &active;
			std::shared_ptr<TextLoadState> owner;
			DWORD owningThreadId;
			com_ptr<EditorBaseControl> view;
			~LoadingState()
			{
				view->ReleaseLexerChangeLease();
				if (::GetCurrentThreadId() == owningThreadId && active == owner)
					active.reset();
			}
		};
		const auto policy = view->AcquireLexerChangeLease();
		LoadingState loadingState{_textLoadState, state, ::GetCurrentThreadId(), view};
		// Only advertise a pending load after its policy lease and cleanup
		// are in place. Allocation failure must leave the view reusable.
		_textLoadState = state;
		auto uiThread = apartment_context();
		auto progress = co_await get_progress_token();
		// Snapshot live policy on the UI thread. In-place undo preservation
		// retains mandatory generic styles; canonical attachment starts plain.
		const auto attachment = view->DocumentAttachmentGeneration();
		const auto options = static_cast<Scintilla::sptr_t>(preserveUndo ?
			view->DocumentForSaveSnapshot().ReplacementOptions() : Scintilla::DocumentOption::StylesNone);
		// Acquire an empty, unattached Document here. Reserving and zeroing
		// the entire text buffer belongs with the other worker-side writes.
		auto pointer = view->PublicWndProc(Scintilla::Message::CreateLoader, 0, options);
		if (!pointer)
			throw_hresult(E_OUTOFMEMORY);
		Scintilla::Internal::Document *nativeDocument = nullptr;
		bool loaderOwnsIndex = false;
		auto releaseLoader = [&](Scintilla::ILoader *loader)
		{
			if (loaderOwnsIndex)
				nativeDocument->ReleaseLineCharacterIndex(Scintilla::LineCharacterIndexType::Utf16);
			loader->Release();
		};
		std::unique_ptr<Scintilla::ILoader, decltype(releaseLoader)> loader(reinterpret_cast<Scintilla::ILoader *>(pointer), releaseLoader);
		co_await resume_background();
		std::exception_ptr failure;
		try
		{
			if (state->canceled.load())
				throw hresult_canceled();
			static_cast<Scintilla::Internal::Document *>(loader.get())->AllocateForEditing(static_cast<Sci::Position>(byteLength));
			uint64_t consumed = 0;
			unsigned int continuationBytes = 0;
			uint8_t nextMin = 0x80, nextMax = 0xbf;
			// Amortize managed stream transitions on large inputs. Partial
			// reads can still end after any byte of a multibyte character.
			Windows::Storage::Streams::Buffer buffer{byteLength >= 1024 * 1024 ? 256U * 1024 : 64U * 1024};
			while (consumed < byteLength)
			{
				if (state->canceled.load())
					throw hresult_canceled();
				const auto request = static_cast<uint32_t>(std::min(uint64_t{buffer.Capacity()}, byteLength - consumed));
				auto received = co_await stream.ReadAsync(buffer, request, Windows::Storage::Streams::InputStreamOptions::Partial);
				if (state->canceled.load())
					throw hresult_canceled();
				const auto count = received.Length();
				if (count == 0 || count > request)
					throw_hresult(HRESULT_FROM_WIN32(ERROR_HANDLE_EOF));
				const auto data = received.data();
				// LF cannot occur inside a valid multibyte sequence. Check once
				// per read rather than once per ASCII run in mixed-script text.
				if (std::memchr(data, '\n', count))
					throw hresult_invalid_argument();
				// Consume runs of complete scalars without re-entering the
				// continuation state for every byte. Leave E0, ED and partial
				// sequences to the range checks across buffer boundaries.
				const auto completeThree = [&](uint32_t at) noexcept {
					return count - at >= 3 && data[at] >= 0xe1 && data[at] <= 0xef && data[at] != 0xed &&
						(data[at + 1] & 0xc0) == 0x80 && (data[at + 2] & 0xc0) == 0x80;
				};
				const auto completeTwo = [&](uint32_t at) noexcept {
					return count - at >= 2 && data[at] >= 0xc2 && data[at] <= 0xdf && (data[at + 1] & 0xc0) == 0x80;
				};
				for (uint32_t i = 0; i < count;)
				{
					const uint8_t value = data[i];
					if (continuationBytes)
					{
						if (value < nextMin || value > nextMax)
							throw hresult_invalid_argument();
						--continuationBytes;
						nextMin = 0x80;
						nextMax = 0xbf;
					}
					else if (value < 0x80)
					{
						if (i + 1 == count || data[i + 1] >= 0x80)
						{
							++i;
							continue;
						}
						const auto ascii = Scintilla::Internal::ASCIIPrefixLength(
							{reinterpret_cast<const char *>(data + i), count - i});
						i += static_cast<uint32_t>(ascii);
						continue;
					}
					else if (completeThree(i))
					{
						do { i += 3; } while (completeThree(i));
						continue;
					}
					else if (completeTwo(i))
					{
						do { i += 2; } while (completeTwo(i));
						continue;
					}
					else if (value >= 0xc2 && value <= 0xdf)
						continuationBytes = 1;
					else if (value >= 0xe0 && value <= 0xef)
					{
						continuationBytes = 2;
						nextMin = value == 0xe0 ? 0xa0 : 0x80;
						nextMax = value == 0xed ? 0x9f : 0xbf;
					}
					else if (value >= 0xf0 && value <= 0xf4)
					{
						if (value == 0xf0 && count - i >= 4 && data[i + 1] >= 0x90 && data[i + 1] <= 0xbf &&
							(data[i + 2] & 0xc0) == 0x80 && (data[i + 3] & 0xc0) == 0x80)
						{
							i += 4;
							continue;
						}
						continuationBytes = 3;
						nextMin = value == 0xf0 ? 0x90 : 0x80;
						nextMax = value == 0xf4 ? 0x8f : 0xbf;
					}
					else
						throw hresult_invalid_argument();
					++i;
				}
				const auto status = loader->AddData(reinterpret_cast<const char *>(data), count);
				if (status == static_cast<int>(Scintilla::Status::BadAlloc))
					throw_hresult(E_OUTOFMEMORY);
				if (status != static_cast<int>(Scintilla::Status::Ok))
					throw_hresult(E_FAIL);
				consumed += count;
				progress(consumed);
			}
			if (continuationBytes)
				throw hresult_invalid_argument();
			if (state->canceled.load())
				throw hresult_canceled();
			auto remainder = co_await stream.ReadAsync(buffer, 1, Windows::Storage::Streams::InputStreamOptions::Partial);
			if (remainder.Length() != 0)
				throw hresult_invalid_argument();
			auto document = loader->ConvertToDocument();
			nativeDocument = static_cast<Scintilla::Internal::Document *>(static_cast<Scintilla::IDocumentEditable *>(document));
			nativeDocument->SetDBCSCodePage(Scintilla::CpUtf8);
			nativeDocument->eolMode = Scintilla::EndOfLine::Cr;
			if (checkpoint)
			{
				co_await checkpoint.FlushAsync();
				auto prefix = get_self<implementation::EditorJournalCheckpoint>(checkpoint)->Prefix();
				::WinUIEditor::NativeJournalFile::Replay(*nativeDocument, prefix, [state]() { return state->canceled.load(); });
			}
			nativeDocument->AllocateLineCharacterIndex(Scintilla::LineCharacterIndexType::Utf16);
			loaderOwnsIndex = true;
		}
		catch (...)
		{
			failure = std::current_exception();
		}
		co_await uiThread;
		if (view->IsFinalized())
			throw_hresult(RO_E_CLOSED);
		if (failure)
			std::rethrow_exception(failure);
		// Stream publication must dispatch synchronously after a TSF batch
		// retires; its notification queue would otherwise copy the full edit.
		co_await view->WaitForTextStoreUnlockAsync();
		if (view->IsFinalized())
			throw_hresult(RO_E_CLOSED);
		progress(byteLength);
		// Reporting progress can reenter the host and finalize the control.
		if (view->IsFinalized())
			throw_hresult(RO_E_CLOSED);
		if (state->canceled.load() || _textLoadState != state)
			throw hresult_canceled();
		if (preserveUndo)
		{
			// Both the stream read and progress/unlock callbacks can outlive
			// the attachment and encoding whose replacement policy was captured.
			if (view->DocumentAttachmentGeneration() != attachment || CodePage() != Scintilla::CpUtf8)
				throw_hresult(E_ILLEGAL_METHOD_CALL);
			view->ReplaceDocumentWithUndo(*nativeDocument, undoToken);
			view->PublicWndProc(Scintilla::Message::SetEOLMode, static_cast<Scintilla::uptr_t>(Scintilla::EndOfLine::Cr), 0);
		}
		else
		{
			view->SetLoadedDocument(*nativeDocument);
			view->PublicWndProc(Scintilla::Message::SetUndoCollection, 1, 0);
			view->PublicWndProc(Scintilla::Message::SetSavePoint, 0, 0);
		}
	}
	void Editor::PasteText(hstring const &text)
	{
		const auto view{_editor.get()};
		if (!view || view->IsFinalized())
			winrt::throw_hresult(RO_E_CLOSED);
		if (!view->Dispatcher().HasThreadAccess()) winrt::throw_hresult(RPC_E_WRONG_THREAD);
		view->PasteText(text);
	}

} // namespace winrt::WinUIEditor::implementation
