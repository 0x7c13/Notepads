// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#pragma once
#include "RegexText.h"
#include <atomic>
#include <chrono>
#include <functional>
#include <memory>
#include <string>
#include <winrt/WinUIEditor.h>

namespace WinUIEditor
{
	// UTF-16 units in a pattern or replacement.
	constexpr size_t MaximumRegexInput = 32768;
	// Literal comparisons finish the current candidate before yielding.
	// Bound worst-case scratch space separately from the ICU input limit.
	constexpr size_t MaximumLiteralInput = 1024 * 1024;
	// A result that carries only a status, like the managed SearchResult(status).
	inline winrt::WinUIEditor::EditorSearchResult StatusResult(winrt::WinUIEditor::EditorSearchStatus status) noexcept
	{
		return {status, -1, -1, 0, 0, -1};
	}
	struct RegexJob
	{
		std::atomic<bool> canceled{false};
		std::chrono::steady_clock::time_point deadline{std::chrono::steady_clock::now() + std::chrono::seconds(2)};
		winrt::WinUIEditor::EditorSearchStatus Interruption() const noexcept;
		void Check() const;
	};
	struct RegexFailure
	{
		winrt::WinUIEditor::EditorSearchStatus status;
		int32_t offset{-1};
	};
	struct RegexRequest
	{
		std::wstring pattern;
		std::wstring replacement;
		bool matchCase{};
		bool previous{};
		bool wrap{};
		bool replace{};
		bool replaceAll{};
		int64_t origin{};
		int64_t excludedEmpty{-1};
		bool literal{};
		bool wholeWord{};
	};
	void RemapLiteralSelection(Scintilla::Internal::Document const &document, Scintilla::Internal::Selection &selection,
		Scintilla::Internal::ReplacementBounds const &bounds, RegexJob const &job);
	winrt::WinUIEditor::EditorSearchResult ReplaceAllLiteral(Scintilla::Internal::Document const &document, SplitText source,
		Scintilla::Internal::Selection &selection, Scintilla::Internal::InlineEdits &plan,
		Scintilla::Internal::ReplacementBounds &bounds, RegexRequest const &request, RegexJob const &job, std::function<void(std::string_view)> const &emit);
	winrt::WinUIEditor::EditorSearchResult RunRegex(SplitText source, RegexRequest const &request,
		RegexJob const &job, bool &hasEdits, std::function<void(std::string_view)> const &emit);
}
