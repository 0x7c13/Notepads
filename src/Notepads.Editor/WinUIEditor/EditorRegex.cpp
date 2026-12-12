// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include "pch.h"
#include "NativeRegex.h"
#include "EditorWrapper.h"
#include "EditorBaseControl.h"
#include "DrainingAsyncOperation.h"
#include "NativeJournal.h"
#include "Helpers.h"

namespace winrt::WinUIEditor::implementation
{
	using Status = WinUIEditor::EditorSearchStatus;
	namespace
	{
		using SearchResult = WinUIEditor::EditorSearchResult;
		using SearchOperation = Windows::Foundation::IAsyncOperation<SearchResult>;
		using RegexOperation = DrainingAsyncOperation<SearchResult, ::WinUIEditor::RegexJob>;

		fire_and_forget CompleteRegexAsync(com_ptr<RegexOperation> operation, SearchOperation worker)
		{
			try
			{
				co_await resume_background();
				auto result = co_await worker;
				operation->Finish(result, result.Status == Status::Canceled ? hresult{HRESULT_FROM_WIN32(ERROR_CANCELLED)} : hresult{S_OK});
			}
			catch (...) { operation->Finish(::WinUIEditor::StatusResult(Status::Failed), to_hresult()); }
		}

		struct ComScope
		{
			HRESULT result{CoInitializeEx(nullptr, COINIT_MULTITHREADED)};
			ComScope() { check_hresult(result); }
			~ComScope() { if (SUCCEEDED(result)) CoUninitialize(); }
		};
		::WinUIEditor::SplitText Split(Scintilla::Internal::SplitView view) noexcept
		{
			return {{view.segment1, view.length1}, {view.segment2 + view.length1, view.length - view.length1}};
		}
		void CheckMemory(uint64_t required)
		{
			if (!::WinUIEditor::HasMemoryHeadroom(required))
				throw ::WinUIEditor::RegexFailure{Status::ResourceLimit};
		}
		struct Candidate
		{
			static constexpr size_t BlockBytes = 65536;
			std::unique_ptr<Scintilla::Internal::Document> document;
			std::unique_ptr<Scintilla::Internal::IContractionState> contraction;
			std::string previousText;
			std::string pending;
			uint64_t baselineBytes{};
			uint64_t notificationBytes{};
			uint64_t undoBytes{};
			bool literal{};

			Candidate(Scintilla::Internal::Document const &source, Scintilla::DocumentOption options, bool isLiteral, bool reserveSourceLength)
				: baselineBytes(source.LengthNoExcept()), undoBytes(source.UndoMemoryUsage(true)), literal(isLiteral)
			{
				// A contiguous source is already owned by the two documents
				// throughout the swap. Only a split buffer needs flattening.
				notificationBytes = source.AllView().length1 == baselineBytes ? 0 : baselineBytes;
				const bool styles = !Scintilla::FlagSet(options, Scintilla::DocumentOption::StylesNone);
				const auto reserveBytes = (baselineBytes + 1) * (literal && !styles ? 1 : 2);
				CheckMemory(undoBytes + notificationBytes + reserveBytes + uint64_t{8 * 1024 * 1024});
				document = std::make_unique<Scintilla::Internal::Document>(options);
				document->SetUndoCollection(false);
				if (reserveSourceLength && baselineBytes < INT32_MAX)
					document->Allocate(static_cast<Sci::Position>(baselineBytes + 1));
				document->eolMode = Scintilla::EndOfLine::Cr;
				document->AllocateLineCharacterIndex(Scintilla::LineCharacterIndexType::Utf16);
				pending.reserve(BlockBytes + Scintilla::Internal::UTF8MaxBytes);
			}
			void Flush(bool final, ::WinUIEditor::RegexJob const &job)
			{
				job.Check();
				size_t count = pending.size();
				if (!final)
				{
					count = std::min(count, BlockBytes);
					while (count < pending.size() && count && Scintilla::Internal::UTF8IsTrailByte(pending[count])) --count;
					// A block may end inside a scalar. Keep that scalar for the next span.
					if (count == pending.size() && count)
					{
						auto start = count - 1;
						while (start && Scintilla::Internal::UTF8IsTrailByte(pending[start])) --start;
						auto lead = static_cast<uint8_t>(pending[start]);
						auto width = lead < 0x80 ? 1u : lead < 0xe0 ? 2u : lead < 0xf0 ? 3u : 4u;
						if (count - start < width) count = start;
					}
				}
				if (!count) return;
				if (static_cast<uint64_t>(document->LengthNoExcept()) + count > INT32_MAX)
					throw ::WinUIEditor::RegexFailure{Status::ResourceLimit};
				// Already committed candidate bytes count towards AppMemoryUsage.
				// Allow for gap growth and the largest line-index reallocation.
				// The exact sparse payload becomes known at the end of the scan.
				const auto length = static_cast<uint64_t>(document->LengthNoExcept()) + count;
				const auto growth = std::max(2 * length, (static_cast<uint64_t>(document->LinesTotal()) + count) * 16);
				CheckMemory(undoBytes + (literal ? notificationBytes + growth : baselineBytes * 2 + length * 6) + 8 * 1024 * 1024);
				auto status = document->AddData(pending.data(), static_cast<Sci_Position>(count));
				if (status != static_cast<int>(Scintilla::Status::Ok))
					throw ::WinUIEditor::RegexFailure{Status::ResourceLimit};
				pending.erase(0, count);
			}
			void Emit(std::string_view bytes, ::WinUIEditor::RegexJob const &job)
			{
				while (!bytes.empty())
				{
					job.Check();
					auto count = std::min(bytes.size(), BlockBytes - pending.size());
					pending.append(bytes.data(), count);
					bytes.remove_prefix(count);
					if (pending.size() == BlockBytes) Flush(false, job);
				}
			}
			void Prepare(Scintilla::Internal::Document const &source, ::WinUIEditor::RegexJob const &job,
				const Scintilla::Internal::ReplacementBounds *bounds)
			{
				Flush(true, job);
				// An empty regex match replaced by nothing on an empty document
				// appends no action, so the clone retains the entire redo branch.
				if (!baselineBytes && !document->LengthNoExcept())
					CheckMemory(source.UndoMemoryUsage() + 8 * 1024 * 1024);
				if (bounds)
					CheckMemory(undoBytes + notificationBytes + bounds->Payload() +
						static_cast<uint64_t>(bounds->spans.size()) * 64 + 8 * 1024 * 1024);
				auto check = [&]() { job.Check(); CheckMemory(1024 * 1024); };
				source.PrepareLeasedReplacement(*document, check, bounds);
				if (bounds) CheckMemory(notificationBytes + 8 * 1024 * 1024);
				contraction = Scintilla::Internal::ContractionStateCreate(source.IsLarge());
				contraction->InsertLines(0, source.LinesTotal() - 1);
				if (!notificationBytes) return;
				auto view = Split(source.AllView());
				previousText.reserve(static_cast<size_t>(baselineBytes));
				for (auto segment : {view.first, view.second})
				{
					while (!segment.empty())
					{
						check();
						auto count = std::min(size_t{65536}, segment.size());
						previousText.append(segment.data(), count);
						segment.remove_prefix(count);
					}
				}
			}
		};
	}

	uint64_t Editor::DocumentRevision()
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized()) throw_hresult(RO_E_CLOSED);
		return view->DocumentRevision();
	}
	uint64_t Editor::SelectionRevision()
	{
		auto view = _editor.get();
		if (!view || view->IsFinalized()) throw_hresult(RO_E_CLOSED);
		return view->SelectionRevision();
	}
	Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> Editor::FindRegexAsync(
		hstring pattern, bool matchCase, int64_t origin, bool previous, bool wrap, int64_t excludedEmpty)
	{
		auto job = std::make_shared<::WinUIEditor::RegexJob>();
		auto operation = make_self<RegexOperation>(job);
		if (pattern.size() > ::WinUIEditor::MaximumRegexInput)
		{
			operation->Finish(::WinUIEditor::StatusResult(Status::ResourceLimit));
			return operation.as<SearchOperation>();
		}
		::WinUIEditor::RegexRequest request{std::wstring(pattern), {}, matchCase, previous, wrap, false, false, origin, excludedEmpty};
		CompleteRegexAsync(operation, RunRegexOperationAsync(std::move(request), std::move(job)));
		return operation.as<SearchOperation>();
	}
	Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> Editor::ReplaceRegexAsync(
		hstring pattern, bool matchCase, hstring replacement, int64_t origin, bool previous, bool replaceAll)
	{
		return ReplaceRegexWithEmptyExclusionAsync(std::move(pattern), matchCase, std::move(replacement), origin, previous, replaceAll, -1);
	}
	Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> Editor::ReplaceRegexWithEmptyExclusionAsync(
		hstring pattern, bool matchCase, hstring replacement, int64_t origin, bool previous, bool replaceAll, int64_t excludedEmpty)
	{
		auto job = std::make_shared<::WinUIEditor::RegexJob>();
		auto operation = make_self<RegexOperation>(job);
		if (pattern.size() > ::WinUIEditor::MaximumRegexInput || replacement.size() > ::WinUIEditor::MaximumRegexInput)
		{
			operation->Finish(::WinUIEditor::StatusResult(Status::ResourceLimit));
			return operation.as<SearchOperation>();
		}
		::WinUIEditor::RegexRequest request{std::wstring(pattern), std::wstring(replacement), matchCase, previous, false, true, replaceAll, origin, excludedEmpty};
		if (replaceAll) { request.previous = false; request.origin = 0; request.excludedEmpty = -1; }
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (const auto view = _editor.get()) view->RegisterRegexCancellationForDiagnostics(operation.as<Windows::Foundation::IAsyncInfo>());
#endif
		CompleteRegexAsync(operation, RunRegexOperationAsync(std::move(request), std::move(job)));
		return operation.as<SearchOperation>();
	}
	Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> Editor::ReplaceAllLiteralAsync(
		hstring const &pattern, bool matchCase, bool wholeWord, hstring const &replacement)
	{
		auto job = std::make_shared<::WinUIEditor::RegexJob>();
		// Literal scans are cancellable at each bounded slice, without ICU's timeout.
		job->deadline = std::chrono::steady_clock::time_point::max();
		auto operation = make_self<RegexOperation>(job);
		if (pattern.size() > ::WinUIEditor::MaximumLiteralInput ||
			(replacement.size() > ::WinUIEditor::MaximumLiteralInput &&
			 !::WinUIEditor::HasMemoryHeadroom(8ULL * replacement.size())))
		{
			operation->Finish(::WinUIEditor::StatusResult(Status::ResourceLimit));
			return operation.as<SearchOperation>();
		}
		::WinUIEditor::RegexRequest request{std::wstring(pattern), std::wstring(replacement), matchCase};
		request.replace = request.replaceAll = request.literal = true;
		request.wholeWord = wholeWord;
		CompleteRegexAsync(operation, RunRegexOperationAsync(std::move(request), std::move(job)));
		return operation.as<SearchOperation>();
	}

	Windows::Foundation::IAsyncOperation<WinUIEditor::EditorSearchResult> Editor::RunRegexOperationAsync(
		::WinUIEditor::RegexRequest request, std::shared_ptr<::WinUIEditor::RegexJob> job)
	{
		auto lifetime = get_strong();
		auto view = _editor.get();
		auto result = ::WinUIEditor::StatusResult(Status::Stale);
		if (!view || view->IsFinalized()) co_return result;
		if (!view->Dispatcher().HasThreadAccess()) throw_hresult(RPC_E_WRONG_THREAD);
		if (_regexJob || (request.replace ? (_textLoadState && !_textLoadState->canceled.load()) : DocumentReplacementPending())) co_return result;
		if (CodePage() != Scintilla::CpUtf8 || request.origin < 0 || request.origin > Length() ||
			request.excludedEmpty < -1 || request.excludedEmpty > Length()) throw hresult_invalid_argument();
		if (request.replace && (ReadOnly() || !view->IsEnabled())) { result.Status = Status::ReadOnly; co_return result; }
		const auto policy = view->AcquireLexerChangeLease();
		_regexJob = job;
		struct ActiveJob
		{
			std::shared_ptr<::WinUIEditor::RegexJob> &active;
			com_ptr<EditorBaseControl> view;
			DWORD threadId{GetCurrentThreadId()};
			~ActiveJob() { view->ReleaseLexerChangeLease(); if (GetCurrentThreadId() == threadId) active.reset(); }
		} active{_regexJob, view};
		auto owner = apartment_context();
		const auto owningThreadId = GetCurrentThreadId();
		bool disconnected = false;
		view->AcquireReadLease();
		struct ReadLease
		{
			com_ptr<EditorBaseControl> view;
			DWORD ownerThread;
			bool &disconnected;
			bool held{true};
			void Release()
			{
				held = false;
				view->ReleaseReadLease();
			}
			~ReadLease()
			{
				if (!held) return;
				if (GetCurrentThreadId() != ownerThread && !disconnected) std::terminate();
				view->ReleaseReadLease();
			}
		} lease{view, owningThreadId, disconnected};
		auto revision = view->DocumentRevision();
		auto selectionRevision = view->SelectionRevision();
		auto const &document = view->LeasedDocument();
		if (document.LengthNoExcept() > INT32_MAX) { result.Status = Status::ResourceLimit; co_return result; }
		auto source = Split(document.AllView());
		std::optional<Scintilla::Internal::Selection> mappedSelection;
		Scintilla::Internal::InlineEdits edits;
		Scintilla::Internal::ReplacementBounds bounds;
		if (request.literal) {
			mappedSelection = view->CopySelectionState();
			bounds.originalTop = view->TopDocumentPosition();
		}
		std::shared_ptr<::WinUIEditor::NativeDocumentJournal> journal;
		if (request.replaceAll) journal = view->PrepareJournalReplacement();
		struct JournalPreparation
		{
			std::shared_ptr<::WinUIEditor::NativeDocumentJournal> journal;
			~JournalPreparation() { if (journal && journal->PreparingReplacement()) journal->AbandonReplacement(); }
		} preparation{journal};
		std::unique_ptr<Candidate> candidate;
		std::string replacementText;
		// A byte/undo read lease does not freeze optional lexer storage. Snapshot
		// its policy on the UI thread; optional styles are rebuilt after commit.
		// Generic SCI_SETILEXER documents retain their mandatory style policy.
		const auto candidateOptions = document.ReplacementOptions();
		co_await resume_background();
		try
		{
			ComScope com;
			auto ensureCandidate = [&]() {
				if (!candidate) candidate = std::make_unique<Candidate>(document, candidateOptions, request.literal,
					request.literal && bounds.sameLength);
			};
			const auto emit = [&](std::string_view bytes)
			{
				if (!request.replaceAll)
				{
					replacementText.append(bytes);
					return;
				}
				ensureCandidate();
				candidate->Emit(bytes, *job);
			};
			result = request.literal ? ::WinUIEditor::ReplaceAllLiteral(document, source, *mappedSelection, edits, bounds, request, *job, emit) :
				::WinUIEditor::RunRegex(source, request, *job, emit);
			if (request.replaceAll && result.Status == Status::Found)
			{
				if (!edits.prepared) {
					ensureCandidate();
					candidate->Prepare(document, *job, request.literal ? &bounds : nullptr);
				}
				if (journal) {
					const auto check = [&]() { job->Check(); };
					if (edits.prepared)
						journal->StageInline(edits, check);
					else journal->StageReplacement(candidate->document->AllView(), check, request.literal ? &bounds : nullptr);
				}
			}
		}
		catch (::WinUIEditor::RegexFailure const &failure) { result.Status = failure.status; result.ErrorOffset = failure.offset; }
		catch (std::bad_alloc const &) { result.Status = Status::ResourceLimit; }
		catch (...) { result.Status = Status::Failed; }
		result.Revision = revision;
		result.SelectionRevision = selectionRevision;
		bool committed = false;
		try
		{
			co_await owner;
			if (request.replace && result.Status == Status::Found && !view->IsFinalized())
				co_await view->WaitForTextStoreUnlockAsync();
			if (job->canceled.load()) result.Status = Status::Canceled;
			else if (view->IsFinalized() || revision != view->DocumentRevision() || selectionRevision != view->SelectionRevision()) result.Status = Status::Stale;
			else if (request.replace && !view->IsEnabled()) result.Status = Status::ReadOnly;
			if (request.replaceAll && result.Status == Status::Found)
			{
				if (edits.prepared) view->PublishInlineEdits(edits, mappedSelection.value());
				else view->PublishPreparedReplacement(*candidate->document,
					candidate->previousText.empty() ? nullptr : candidate->previousText.data(), std::move(candidate->contraction), true,
					mappedSelection ? &*mappedSelection : nullptr, bounds);
				committed = true;
				if (journal) journal->CommitReplacement();
				result.Revision = view->DocumentRevision();
				result.SelectionRevision = view->SelectionRevision();
			}
			else if (request.replace && result.Status == Status::Found)
			{
				// One ordinary range edit: undone in place and journaled like typing.
				lease.Release();
				if (ReadOnly()) result.Status = Status::ReadOnly;
				else
				{
					view->PublicWndProc(Scintilla::Message::SetTargetRange,
						static_cast<Scintilla::uptr_t>(result.Start), static_cast<Scintilla::sptr_t>(result.End));
					view->PublicWndProc(Scintilla::Message::ReplaceTarget,
						static_cast<Scintilla::uptr_t>(replacementText.size()), reinterpret_cast<Scintilla::sptr_t>(replacementText.data()));
					result.End = result.Start + static_cast<int64_t>(replacementText.size());
					result.Revision = view->DocumentRevision();
					result.SelectionRevision = view->SelectionRevision();
				}
			}
		}
		catch (hresult_error const &error)
		{
			disconnected = GetCurrentThreadId() != owningThreadId && ::WinUIEditor::IsApartmentDisconnected(error.code());
			if (!disconnected && GetCurrentThreadId() != owningThreadId) std::terminate();
			result.Status = disconnected ? Status::Canceled :
				(error.code() == RO_E_CLOSED && view->IsFinalized() ?
					(!committed && job->canceled.load() ? Status::Canceled : Status::Stale) : Status::Failed);
		}
		catch (std::bad_alloc const &)
		{
			if (GetCurrentThreadId() != owningThreadId) std::terminate();
			result.Status = Status::ResourceLimit;
		}
		catch (...)
		{
			if (GetCurrentThreadId() != owningThreadId) std::terminate();
			result.Status = Status::Failed;
		}
		if (!committed && journal)
		{
			co_await resume_background();
			journal->AbortReplacementOnWorker();
			if (!disconnected)
			{
				try { co_await owner; }
				catch (hresult_error const &error)
				{
					if (!::WinUIEditor::IsApartmentDisconnected(error.code()) || GetCurrentThreadId() == owningThreadId) std::terminate();
					disconnected = true;
				}
			}
			journal->FinishReplacement();
		}
		if (disconnected) view->FinalizeAfterApartmentClosed();
		co_return result;
	}
}
