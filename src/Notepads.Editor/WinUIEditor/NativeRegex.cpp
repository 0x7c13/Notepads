// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include "pch.h"
#include "NativeRegex.h"
#include "Helpers.h"
#include "RegexReplacement.h"
#include <list>

namespace WinUIEditor
{
	using Status = winrt::WinUIEditor::EditorSearchStatus;
	namespace
	{
		using Matcher = std::unique_ptr<URegularExpression, decltype(&uregex_close)>;
		constexpr int32_t MaximumGroups = 1024;
		struct CacheEntry
		{
			std::wstring pattern;
			bool matchCase;
			Matcher expression;
		};
		std::mutex CacheMutex;
		std::list<CacheEntry> PatternCache;

		void CheckIcu(UErrorCode error, RegexJob const &job, int32_t offset = -1)
		{
			job.Check();
			if (U_SUCCESS(error)) return;
			if (error == U_REGEX_TIME_OUT) throw RegexFailure{Status::TimedOut};
			if (error == U_REGEX_STACK_OVERFLOW || error == U_MEMORY_ALLOCATION_ERROR || error == U_BUFFER_OVERFLOW_ERROR)
				throw RegexFailure{Status::ResourceLimit};
			throw RegexFailure{Status::InvalidPattern, offset};
		}
		Matcher Compile(RegexRequest const &request, RegexJob const &job)
		{
			if (request.pattern.size() > MaximumRegexInput || request.replacement.size() > MaximumRegexInput)
				throw RegexFailure{Status::ResourceLimit};
			UErrorCode error = U_ZERO_ERROR;
			{
				std::lock_guard guard(CacheMutex);
				for (auto entry = PatternCache.begin(); entry != PatternCache.end(); ++entry)
				{
					if (entry->matchCase == request.matchCase && entry->pattern == request.pattern)
					{
						auto result = Matcher(uregex_clone(entry->expression.get(), &error), uregex_close);
						PatternCache.splice(PatternCache.begin(), PatternCache, entry);
						CheckIcu(error, job);
						return result;
					}
				}
			}
			UParseError parse{};
			auto flags = UREGEX_MULTILINE | (request.matchCase ? 0 : UREGEX_CASE_INSENSITIVE);
			Matcher compiled(uregex_open(reinterpret_cast<UChar const *>(request.pattern.data()),
				static_cast<int32_t>(request.pattern.size()), flags, &parse, &error), uregex_close);
			CheckIcu(error, job, parse.offset);
			if (uregex_groupCount(compiled.get(), &error) > MaximumGroups) throw RegexFailure{Status::ResourceLimit};
			Matcher result(uregex_clone(compiled.get(), &error), uregex_close);
			CheckIcu(error, job);
			{
				std::lock_guard guard(CacheMutex);
				PatternCache.push_front({request.pattern, request.matchCase, std::move(compiled)});
				if (PatternCache.size() > 8) PatternCache.pop_back();
			}
			return result;
		}
		UBool U_CALLCONV MatchCallback(const void *context, int32_t) noexcept
		{
			return static_cast<RegexJob const *>(context)->Interruption() == Status::Found;
		}
		struct ScanProgress
		{
			RegexJob const &job;
			mutable uint32_t calls{};
		};
		UBool U_CALLCONV FindCallback(const void *context, int64_t) noexcept
		{
			// ICU calls this per scanned start position, so the clock is read every 1024 calls.
			auto const &progress = *static_cast<ScanProgress const *>(context);
			if (progress.job.canceled.load()) return false;
			return ++progress.calls % 1024 != 0 || progress.job.Interruption() == Status::Found;
		}
		struct Token
		{
			enum class Kind { Literal, Group, Prefix, Suffix, Entire, Last } kind;
			std::string literal;
			int32_t group{};
		};
		std::string CanonicalLiteral(std::wstring_view input)
		{
			const auto canonical = CanonicalReplacementLiteral(input);
			if (canonical.empty()) return {};
			auto length = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, canonical.data(), static_cast<int>(canonical.size()), nullptr, 0, nullptr, nullptr);
			if (!length) throw RegexFailure{Status::InvalidReplacement};
			std::string result(static_cast<size_t>(length), '\0');
			if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, canonical.data(), static_cast<int>(canonical.size()), result.data(), length, nullptr, nullptr))
				throw RegexFailure{Status::InvalidReplacement};
			return result;
		}
		std::vector<Token> ParseTemplate(URegularExpression *matcher, std::wstring_view replacement, bool expand, RegexJob const &job)
		{
			std::vector<Token> tokens;
			if (!expand) return {{Token::Kind::Literal, CanonicalLiteral(replacement)}};
			UErrorCode error = U_ZERO_ERROR;
			auto groups = uregex_groupCount(matcher, &error);
			size_t literalStart = 0;
			for (size_t i = 0; i < replacement.size(); ++i)
			{
				job.Check();
				if (replacement[i] != L'$' || i + 1 == replacement.size()) continue;
				Token token{Token::Kind::Literal, {}};
				auto end = i + 2;
				auto next = replacement[i + 1];
				bool recognized = true;
				if (next == L'$') token.literal = "$";
				else if (next == L'&') token.kind = Token::Kind::Group;
				else if (next == L'`') token.kind = Token::Kind::Prefix;
				else if (next == L'\'') token.kind = Token::Kind::Suffix;
				else if (next == L'_') token.kind = Token::Kind::Entire;
				else if (next == L'+') token.kind = Token::Kind::Last;
				else
				{
					std::wstring_view name;
					if (next == L'{')
					{
						auto close = replacement.find(L'}', i + 2);
						if (close != std::wstring_view::npos) { name = replacement.substr(i + 2, close - i - 2); end = close + 1; }
					}
					else if (next >= L'0' && next <= L'9')
					{
						while (end < replacement.size() && replacement[end] >= L'0' && replacement[end] <= L'9') ++end;
						name = replacement.substr(i + 1, end - i - 1);
					}
					int32_t group = -1;
					if (!name.empty())
					{
						bool digits = true;
						int64_t number = 0;
						for (auto digit : name)
						{
							if (digit < L'0' || digit > L'9') { digits = false; break; }
							number = std::min(int64_t{INT32_MAX} + 1, number * 10 + digit - L'0');
						}
						if (digits) group = number <= groups ? static_cast<int32_t>(number) : -1;
						else if (next == L'{')
						{
							error = U_ZERO_ERROR;
							group = uregex_groupNumberFromName(matcher, reinterpret_cast<UChar const *>(name.data()), static_cast<int32_t>(name.size()), &error);
							if (U_FAILURE(error)) group = -1;
						}
					}
					recognized = group >= 0;
					token.kind = Token::Kind::Group;
					token.group = group;
				}
				if (!recognized) continue;
				if (i > literalStart) tokens.push_back({Token::Kind::Literal, CanonicalLiteral(replacement.substr(literalStart, i - literalStart))});
				tokens.push_back(std::move(token));
				i = end - 1;
				literalStart = end;
			}
			if (literalStart < replacement.size()) tokens.push_back({Token::Kind::Literal, CanonicalLiteral(replacement.substr(literalStart))});
			return tokens;
		}
		void EmitRange(SplitText source, int64_t start, int64_t end, RegexJob const &job, std::function<void(std::string_view)> const &emit)
		{
			while (start < end)
			{
				job.Check();
				const bool first = start < static_cast<int64_t>(source.first.size());
				auto span = first ? source.first : source.second;
				const auto offset = static_cast<size_t>(first ? start : start - source.first.size());
				const auto count = std::min({size_t{65536}, span.size() - offset, static_cast<size_t>(end - start)});
				emit(span.substr(offset, count));
				start += count;
			}
		}
		void Expand(URegularExpression *matcher, SplitText source, std::vector<Token> const &tokens, RegexJob const &job,
			std::function<void(std::string_view)> const &emit)
		{
			std::string buffer;
			buffer.reserve(65536);
			auto canonicalEmit = [&](std::string_view bytes)
			{
				CanonicalReplacementSource(bytes, buffer);
				emit(buffer);
			};
			UErrorCode error = U_ZERO_ERROR;
			for (auto const &token : tokens)
			{
				job.Check();
				if (token.kind == Token::Kind::Literal) { emit(token.literal); continue; }
				int64_t start = 0, end = source.Length();
				if (token.kind == Token::Kind::Prefix) end = uregex_start64(matcher, 0, &error);
				else if (token.kind == Token::Kind::Suffix) start = uregex_end64(matcher, 0, &error);
				else if (token.kind == Token::Kind::Group || token.kind == Token::Kind::Last)
				{
					auto group = token.group;
					if (token.kind == Token::Kind::Last)
					{
						group = uregex_groupCount(matcher, &error);
						while (group > 0 && uregex_start64(matcher, group, &error) < 0) --group;
						if (group == 0 && uregex_groupCount(matcher, &error) != 0) continue;
					}
					start = uregex_start64(matcher, group, &error);
					end = uregex_end64(matcher, group, &error);
				}
				CheckIcu(error, job);
				if (start >= 0) EmitRange(source, start, end, job, canonicalEmit);
			}
		}
	}

	Status RegexJob::Interruption() const noexcept
	{
		if (canceled.load()) return Status::Canceled;
		if (std::chrono::steady_clock::now() >= deadline) return Status::TimedOut;
		return Status::Found;
	}
	void RegexJob::Check() const
	{
		auto status = Interruption();
		if (status != Status::Found) throw RegexFailure{status};
	}
	// Keep original word boundaries. Delay construction of a second document
	// until we know this is not a bounded incremental transaction.
	winrt::WinUIEditor::EditorSearchResult ReplaceAllLiteral(Scintilla::Internal::Document const &document, SplitText source,
		Scintilla::Internal::Selection &selection, Scintilla::Internal::InlineEdits &plan,
		Scintilla::Internal::ReplacementBounds &bounds, RegexRequest const &request, RegexJob const &job,
		std::function<void(std::string_view)> const &emit)
	{
		auto result = StatusResult(Status::NotFound);
		if (request.pattern.empty()) return result;
		plan.replacement = Scintilla::Internal::Document::TransformLineEnds(winrt::to_string(request.replacement), Scintilla::EndOfLine::Cr);
		const auto &replacement = plan.replacement;
		const auto flags = (request.matchCase ? Scintilla::FindOption::MatchCase : Scintilla::FindOption::None) |
			(request.wholeWord ? Scintilla::FindOption::WholeWord : Scintilla::FindOption::None);
		Scintilla::Internal::CaseFolderUnicode folder;
		const Scintilla::Internal::LiteralPattern pattern(winrt::to_string(request.pattern), flags, folder);
		Scintilla::Internal::SelectionPosition top(bounds.originalTop);
		Sci::Position cursor = 0, length = 0;
		int64_t delta = 0, emitted = 0;
		bool streaming = false;
		size_t changed = 0;
		// Bound synchronous notifications and the amount of text which must
		// be reversible without allocation during publication.
		const size_t maxEdits = source.Length() < 1024 * 1024 ? 32 : 128;
		constexpr size_t maxJournalEdits = 4096;
		constexpr size_t byteBudget = 128 * 1024;
		auto stream = [&](int64_t start, int64_t end) {
			EmitRange(source, emitted, start, job, emit);
			emit(replacement);
			emitted = end;
		};
		auto beginStream = [&]() {
			int64_t shift = 0;
			for (const auto &edit : plan.edits) {
				const auto start = edit.position - shift;
				stream(start, start + static_cast<int64_t>(edit.removed.size()));
				shift += static_cast<int64_t>(replacement.size()) - static_cast<int64_t>(edit.removed.size());
			}
			streaming = true;
		};
		while (cursor < source.Length())
		{
			job.Check();
			const auto [found, next] = document.FindLiteralSlice(cursor, 0, pattern, length, folder, false);
			if (found < 0) {
				cursor = next;
				continue;
			}
			if (length <= 0) throw RegexFailure{Status::Failed};
			const auto position = static_cast<Sci::Position>(found + delta);
			delta += static_cast<int64_t>(replacement.size()) - length;
			if (source.Length() + delta > INT32_MAX) throw RegexFailure{Status::ResourceLimit};
			const auto inserted = static_cast<Sci::Position>(replacement.size());
			if (!result.MatchCount) {
				bounds.start = found;
				bounds.oldFirstEnd = found + length;
				bounds.newFirstEnd = position + inserted;
				bounds.oldMiddle = bounds.oldFirstEnd;
				bounds.newMiddle = bounds.newFirstEnd;
			} else if (!inserted && bounds.oldMiddle == bounds.oldFirstEnd) {
				// Undo coalesces consecutive deletes at the same position. Keep
				// the first untouched gap outside the compressed middle.
				if (found == bounds.oldFirstEnd) bounds.oldFirstEnd = found + length;
				bounds.oldMiddle = found == bounds.oldEnd ? bounds.oldFirstEnd : found;
				bounds.newMiddle = position;
			}
			bounds.oldLastStart = found;
			bounds.newLastStart = position;
			bounds.oldEnd = found + length;
			bounds.newEnd = position + inserted;
			if (!streaming) {
				changed += static_cast<size_t>(length) + replacement.size();
				if (plan.edits.size() == maxJournalEdits || changed > byteBudget ||
					(plan.edits.size() >= maxEdits && changed * 8 > static_cast<size_t>(source.Length())))
					beginStream();
			}
			if (streaming) stream(found, found + length);
			else {
				std::string removed(static_cast<size_t>(length), '\0');
				document.GetCharRange(removed.data(), found, length);
				plan.edits.push_back({position, std::move(removed)});
			}
			selection.MovePositions(false, position, length);
			const bool afterMatch = top.Position() >= position + length;
			top.MoveForInsertDelete(false, position, length, false);
			if (inserted) {
				selection.MovePositions(true, position, inserted);
				top.MoveForInsertDelete(true, position, inserted, afterMatch);
			}
			cursor = found + length;
			result = {Status::Found, found, cursor, result.MatchCount + 1, 0, -1};
		}
		if (!result.MatchCount) return result;
		bounds.mappedTop = top.Position();
		if (!streaming) {
			// Even if line structure or notification count requires a shadow
			// document, a complete bounded list still permits a delta journal.
			plan.finalLength = static_cast<Sci::Position>(source.Length() + delta);
			if (plan.edits.size() <= maxEdits) {
				const uint64_t branch = document.CanRedo() ? document.UndoMemoryUsage() : 0;
				if (!HasMemoryHeadroom(branch + changed + 1024 * 1024)) throw RegexFailure{Status::ResourceLimit};
				if (document.PrepareInlineEdits(plan, [&]() {
					job.Check();
					if (!HasMemoryHeadroom(1024 * 1024)) throw RegexFailure{Status::ResourceLimit};
				})) return result;
			}
			beginStream();
		}
		EmitRange(source, emitted, source.Length(), job, emit);
		return result;
	}

	winrt::WinUIEditor::EditorSearchResult RunRegex(SplitText source, RegexRequest const &request,
		RegexJob const &job, std::function<void(std::string_view)> const &emit)
	{
		job.Check();
		auto matcher = Compile(request, job);
		UErrorCode error = U_ZERO_ERROR;
		UText text = UTEXT_INITIALIZER;
		OpenSplitText(&text, source, &error);
		auto closeText = std::unique_ptr<UText, decltype(&utext_close)>(&text, utext_close);
		uregex_setUText(matcher.get(), &text, &error);
		uregex_setMatchCallback(matcher.get(), MatchCallback, &job, &error);
		ScanProgress progress{job};
		uregex_setFindProgressCallback(matcher.get(), FindCallback, &progress, &error);
		uregex_setTimeLimit(matcher.get(), 2000, &error);
		uregex_setStackLimit(matcher.get(), 8 * 1024 * 1024, &error);
		CheckIcu(error, job);
		auto result = StatusResult(Status::NotFound);
		std::vector<Token> tokens;
		if (request.replace) tokens = ParseTemplate(matcher.get(), request.replacement, request.replaceAll, job);
		int64_t tail = 0;
		auto enumerate = [&](int64_t origin, bool previous, bool all)
		{
			auto found = uregex_find64(matcher.get(), previous || all ? 0 : origin, &error);
			while (found && U_SUCCESS(error))
			{
				job.Check();
				auto start = uregex_start64(matcher.get(), 0, &error);
				auto end = uregex_end64(matcher.get(), 0, &error);
				CheckIcu(error, job);
				if (previous && start > origin) break;
				bool eligible = !previous || end <= origin;
				if (start == end && start == request.excludedEmpty) eligible = false;
				if (eligible)
				{
					result = {Status::Found, start, end, result.MatchCount + 1, 0, -1};
					if (all)
					{
						EmitRange(source, tail, start, job, emit);
						Expand(matcher.get(), source, tokens, job, emit);
						tail = end;
					}
					else if (!previous) break;
				}
				found = uregex_findNext(matcher.get(), &error);
			}
			CheckIcu(error, job);
		};
		enumerate(request.origin, request.previous, request.replaceAll);
		if (result.Status == Status::NotFound && request.wrap && !request.replace)
			enumerate(request.previous ? source.Length() : 0, request.previous, false);
		if (request.replace && result.Status == Status::Found)
		{
			if (request.replaceAll)
				EmitRange(source, tail, source.Length(), job, emit);
			else
			{
				// A single replacement is one literal token and emits only its text;
				// the caller edits [Start, End).
				Expand(matcher.get(), source, tokens, job, emit);
				result.MatchCount = 1;
			}
		}
		job.Check();
		if (!request.replace && result.Status == Status::Found) result.MatchCount = 1;
		return result;
	}
}
