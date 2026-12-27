// Scintilla source code edit control
/** @file CellBuffer.h
 ** Manages the text of the document.
 **/
// Copyright 1998-2004 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#ifndef CELLBUFFER_H
#define CELLBUFFER_H
#include <atomic>
#include <functional>

namespace Scintilla::Internal {

#if defined(_DEBUG) || defined(NOTEPADS_NATIVE_BIDI_TESTS) || defined(NOTEPADS_EDITOR_DIAGNOSTICS)
void FailStyleAllocationForTesting(int point) noexcept;
void CheckStyleAllocationForTesting(int point);
#endif

struct Failure : public std::runtime_error {
	Status status;
	explicit Failure(Status status_) : std::runtime_error("failure with status"), status(status_) {}
};

// Interface to per-line data that wants to see each line insertion and deletion
class PerLine {
protected:
	// Sparse metadata first extends to the insertion line, then shifts the tail.
	static void ReserveActiveLines(auto &data, Sci::Line line, Sci::Line lines) {
		const auto length = data.Length();
		if (!length) return;
#if defined(_DEBUG) || defined(NOTEPADS_NATIVE_BIDI_TESTS)
		CheckStyleAllocationForTesting(3);
#endif
		data.ReserveInsertion(lines + (line > length ? line - length : 0));
	}
public:
	virtual ~PerLine() = default;
	virtual void Init()=0;
	virtual void ReserveLines(Sci::Line line, Sci::Line lines) = 0;
	virtual void InsertLine(Sci::Line line)=0;
	virtual void InsertLines(Sci::Line line, Sci::Line lines) = 0;
	virtual void RemoveLine(Sci::Line line)=0;
};

// An immutable batch shared by a join's delete/insert actions and any
// pending save readers. Offsets are local to a bounded (8 MiB) batch.
struct JoinedLines {
	// A row ending in a space needs only a 24-byte action header and
	// one deleted CR. At 13 bytes per row that can beat storing both
	// forms. A batch starts at the first separator, omitting one row.
	static constexpr int minimumMappedRowBytes = 12;
	std::string original;
	// For dense short rows the complete output costs less than a
	// separator map and replay buffers. Share both forms with save readers.
	std::string replacement;
	std::vector<uint32_t> breaks;
	void Add(size_t offset, size_t width, bool space) {
		breaks.push_back(static_cast<uint32_t>((offset << 3) | ((width - 1) << 1) | (space ? 1U : 0U)));
	}
	[[nodiscard]] bool Covers(size_t removed, size_t inserted) const noexcept;
	void Render(char *output) const noexcept;
};

class UndoHistory;
class ChangeHistory;
class LiteralSearch;
class Selection;

// Coordinates in the leased source and the candidate. Both buffers are
// available when preparing undo and recovery, so ranges need no text copies.
struct ReplacementBounds {
	struct Span {
		uint32_t oldStart, oldEnd, newStart, newEnd;
	};
	std::vector<Span> spans;
	bool sameLength{};
	bool preservesIndexes{};
	Sci::Position originalTop{}, mappedTop{};
	Sci::Line originalSubLine = -1;
	// Undo spans merge arbitrarily long dense runs. Keep separate, bounded
	// replay ranges for viewport and late selection changes.
	static constexpr uint32_t viewportBytes = 8192;
	std::vector<Span> viewport;
	std::shared_ptr<LiteralSearch> viewportSearch;
	// Installed on the owner thread for the synchronous publication only.
	std::function<void(Selection &)> mapPeerSelection;
	Sci::Position insertedBytes{};
	void Add(Span span);
	void LimitActions(size_t available);
	size_t Payload() const noexcept;
};

// A bounded group of single-line UTF-8 edits in successive document coordinates.
struct InlineEdits {
	static constexpr size_t selectionBudget = 524288;
	struct Edit {
		Sci::Position position;
		std::string removed;
	};
	std::vector<Edit> edits;
	std::string replacement;
	// The UI owns optional style storage. Snapshot its limit before leaving it.
	size_t capacityLimit{SIZE_MAX};
	Sci::Position peakLength{};
	Sci::Position finalLength{};
	bool prepared{};
	std::unique_ptr<UndoHistory> history;
	InlineEdits();
	~InlineEdits();
};

/**
 * The line vector contains information about each of the lines in a cell buffer.
 */
class ILineVector;

enum class ActionType : unsigned char { insert, remove, container };

/**
 * Actions are used to return the information required to report one undo/redo step.
 */
struct Action {
	ActionType at = ActionType::insert;
	bool mayCoalesce = false;
	Sci::Position position = 0;
	const char *data = nullptr;
	Sci::Position lenData = 0;
};

struct SplitView {
	const char *segment1 = nullptr;
	size_t length1 = 0;
	const char *segment2 = nullptr;
	size_t length = 0;

	bool operator==(const SplitView &other) const noexcept {
		return segment1 == other.segment1 && length1 == other.length1 &&
			segment2 == other.segment2 && length == other.length;
	}
	bool operator!=(const SplitView &other) const noexcept {
		return !(*this == other);
	}

	[[nodiscard]] char CharAt(size_t position) const noexcept {
		if (position < length1) {
			return segment1[position];
		}
		if (position < length) {
			return segment2[position];
		}
		return 0;
	}
	[[nodiscard]] const char *ContiguousData(size_t start, size_t count) const noexcept {
		if (!count || start > length || count > length - start) return nullptr;
		if (start >= length1) return segment2 + start;
		return count <= length1 - start ? segment1 + start : nullptr;
	}
};

struct ChangedRange {
	Sci::Position start = Sci::invalidPosition;
	Sci::Position end = Sci::invalidPosition;
	ChangedRange() noexcept = default;
	ChangedRange(Sci::Position start_, Sci::Position end_) noexcept : start(start_), end(end_) {}
	[[nodiscard]] bool Empty() const noexcept {
		return start < 0;
	}
	void Merge(const ChangedRange &cr2) noexcept {
		if (cr2.start >= 0) {
			if (start < 0) {
				*this = cr2;
			} else {
				end = cr2.end;
			}
		}
	}
};

/**
 * Holder for an expandable array of characters that supports undo and line markers.
 * Based on article "Data Structures in a Bit-Mapped Text Editor"
 * by Wilfred J. Hansen, Byte January 1987, page 183.
 */
class CellBuffer {
private:
	bool hasStyles;
	bool optionalStyles{};
	bool styleStorageFailed{};
	bool largeDocument;
	SplitVector<char> substance;
	SplitVector<char> style;
	bool readOnly;
	// Leases belong to this document, never to swapped candidate contents.
	std::atomic<unsigned int> readLease{0};
	Sci::Position inlineCapacity{};
	bool utf8Substance;
	Scintilla::LineEndType utf8LineEnds;

	bool collectingUndo;
	std::unique_ptr<UndoHistory> uh;

	std::unique_ptr<ChangeHistory> changeHistory;

	std::unique_ptr<ILineVector> plv;

	// Sparse, sorted by line. Invalidate in place so bulk substitutions
	// never shift the remainder of the table once per match.
	struct PlainPreviewLine {
		Sci::Line line;
		bool valid;
	};
	std::vector<PlainPreviewLine> plainPreviewLines;
	void InvalidatePlainPreviewLine(Sci::Line line) noexcept;

	[[nodiscard]] bool UTF8LineEndOverlaps(Sci::Position position) const noexcept;
	[[nodiscard]] bool UTF8IsCharacterBoundary(Sci::Position position) const;
	void ResetLineEnds();
	void RecalculateIndexLineStarts(Sci::Line lineFirst, Sci::Line lineLast, bool indexPlainPreviews = false);
	[[nodiscard]] bool MaintainingLineCharacterIndex() const noexcept;
	/// Actions without undo
	void BasicInsertString(Sci::Position position, const char *s, Sci::Position insertLength);
	struct ReplacementSize { Sci::Position bytes; Sci::Line lines; };
	void BasicDeleteChars(Sci::Position position, Sci::Position deleteLength, ReplacementSize replacement = {});
	void DropOptionalStyles() noexcept;
	friend class Document;
	void CopyReplacementIndexes(const CellBuffer &source);
	void ReserveInlineCapacity(Sci::Position extra);
	ReplacementSize ReserveInsertion(Sci::Position position, const char *text, Sci::Position length, Sci::Position removed = 0);
	struct ReplayStorage {
		ReplacementSize peak{}, tail{};
		int lastClear = -1;
		ReplacementSize ForStep(int step) const noexcept { return step == lastClear ? tail : peak; }
	};
	ReplayStorage ReserveReplay(bool redo, int steps);
	void PrepareInlineHistory(InlineEdits &plan, const std::function<void()> &check) const;
	static void AppendInlineHistory(UndoHistory &history, const InlineEdits &plan);
	[[nodiscard]] size_t InlineHistoryBytes(const InlineEdits &plan) const noexcept;
	void ApplyInlineBytes(Sci::Position position, std::string_view bytes, bool insert) noexcept;

public:

	CellBuffer(bool hasStyles_, bool largeDocument_);
	// Deleted so CellBuffer objects can not be copied.
	CellBuffer(const CellBuffer &) = delete;
	CellBuffer(CellBuffer &&) = delete;
	CellBuffer &operator=(const CellBuffer &) = delete;
	CellBuffer &operator=(CellBuffer &&) = delete;
	~CellBuffer() noexcept;
	void PrepareWholeDocumentUndo(const CellBuffer &previous, const std::function<void()> &check = {}, Sci::Position undoToken = 0, const ReplacementBounds *bounds = nullptr);
	size_t UndoMemoryUsage(bool forAppend) const noexcept;
	void SwapContents(CellBuffer &other) noexcept;

	/// Retrieving positions outside the range of the buffer works and returns 0
	[[nodiscard]] char CharAt(Sci::Position position) const noexcept;
	[[nodiscard]] unsigned char UCharAt(Sci::Position position) const noexcept;
	void GetCharRange(char *buffer, Sci::Position position, Sci::Position lengthRetrieve) const;
	[[nodiscard]] char StyleAt(Sci::Position position) const noexcept;
	void GetStyleRange(unsigned char *buffer, Sci::Position position, Sci::Position lengthRetrieve) const;
	[[nodiscard]] bool MatchesTextAndStyle(Sci::Position start, std::string_view text, const unsigned char *styles) const noexcept;
	[[nodiscard]] const char *BufferPointer();
	[[nodiscard]] const char *RangePointer(Sci::Position position, Sci::Position rangeLength) noexcept;
	[[nodiscard]] Sci::Position GapPosition() const noexcept;
	[[nodiscard]] SplitView AllView() const noexcept;

	[[nodiscard]] Sci::Position Length() const noexcept;
	void Allocate(Sci::Position newSize);
	void SetUTF8Substance(bool utf8Substance_) noexcept;
	[[nodiscard]] Scintilla::LineEndType GetLineEndTypes() const noexcept { return utf8LineEnds; }
	void SetLineEndTypes(Scintilla::LineEndType utf8LineEnds_);
	[[nodiscard]] bool ContainsLineEnd(const char *s, Sci::Position length) const noexcept;
	void SetPerLine(PerLine *pl) noexcept;
	[[nodiscard]] Scintilla::LineCharacterIndexType LineCharacterIndex() const noexcept;
	void AllocateLineCharacterIndex(Scintilla::LineCharacterIndexType lineCharacterIndex);
	void ReleaseLineCharacterIndex(Scintilla::LineCharacterIndexType lineCharacterIndex);
	[[nodiscard]] Sci::Line Lines() const noexcept;
	void AllocateLines(Sci::Line lines);
	[[nodiscard]] Sci::Position LineStart(Sci::Line line) const noexcept;
	[[nodiscard]] Sci::Position LineEnd(Sci::Line line) const noexcept;
	[[nodiscard]] bool IsPlainPreviewLine(Sci::Line line) const noexcept;
	[[nodiscard]] Sci::Position IndexLineStart(Sci::Line line, Scintilla::LineCharacterIndexType lineCharacterIndex) const noexcept;
	[[nodiscard]] Sci::Line LineFromPosition(Sci::Position pos) const noexcept;
	[[nodiscard]] Sci::Line LineFromPositionIndex(Sci::Position pos, Scintilla::LineCharacterIndexType lineCharacterIndex) const noexcept;
	void InsertLine(Sci::Line line, Sci::Position position, bool lineStart);
	void RemoveLine(Sci::Line line);
	const char *InsertString(Sci::Position position, const char *s, Sci::Position insertLength, bool &startSequence,
		const std::shared_ptr<const JoinedLines> &join = {});

	/// Setting styles for positions outside the range of the buffer is safe and has no effect.
	/// @return range where style of characters changed.
	ChangedRange SetStyles(Sci::Position position, const char *styles, Sci::Position length) noexcept;
	ChangedRange SetStyleFor(Sci::Position position, Sci::Position length, char value) noexcept;

	const char *DeleteChars(Sci::Position position, Sci::Position deleteLength, bool &startSequence,
		const std::shared_ptr<const JoinedLines> &join = {}, ReplacementSize replacement = {});

	[[nodiscard]] bool IsReadOnly() const noexcept;
	void SetReadOnly(bool set) noexcept;
	void SetReadLease(bool acquire) noexcept {
		if (acquire) readLease.fetch_add(1, std::memory_order_relaxed);
		else readLease.fetch_sub(1, std::memory_order_acq_rel);
	}
	[[nodiscard]] unsigned int ReadLeaseCount() const noexcept { return readLease.load(std::memory_order_acquire); }
	[[nodiscard]] bool IsReadLeaseActive() const noexcept { return ReadLeaseCount() != 0; }
	[[nodiscard]] bool ConfiguredReadOnly() const noexcept { return readOnly; }
	[[nodiscard]] bool IsLarge() const noexcept;
	[[nodiscard]] bool HasStyles() const noexcept;
	[[nodiscard]] bool StyleStorageIsOptional() const noexcept { return optionalStyles; }
	[[nodiscard]] bool SetStyleStorage(bool enabled, bool optional = true);
	[[nodiscard]] bool StyleStorageFailed() const noexcept { return styleStorageFailed; }

	/// The save point is a marker in the undo stack where the container has stated that
	/// the buffer was saved. Undo and redo can move over the save point.
	void SetSavePoint();
	[[nodiscard]] bool IsSavePoint() const noexcept;

	void TentativeStart() noexcept;
	void TentativeCommit() noexcept;
	[[nodiscard]] bool TentativeActive() const noexcept;
	[[nodiscard]] int TentativeSteps() noexcept;

	bool SetUndoCollection(bool collectUndo) noexcept;
	[[nodiscard]] bool IsCollectingUndo() const noexcept;
	void BeginUndoAction(bool mayCoalesce=false) noexcept;
	void EndUndoAction() noexcept;
	[[nodiscard]] int UndoSequenceDepth() const noexcept;
	[[nodiscard]] bool AfterUndoSequenceStart() const noexcept;
	void AddUndoAction(Sci::Position token, bool mayCoalesce);
	void DeleteUndoHistory() noexcept;

	/// To perform an undo, StartUndo is called to retrieve the number of steps, then UndoStep is
	/// called that many times. Similarly for redo.
	[[nodiscard]] bool CanUndo() const noexcept;
	int StartUndo() noexcept;
	[[nodiscard]] Action GetUndoStep() const noexcept;
	void PerformUndoStep(ReplacementSize replacement = {});
	[[nodiscard]] bool CanRedo() const noexcept;
	int StartRedo() noexcept;
	[[nodiscard]] Action GetRedoStep() const noexcept;
	void PerformRedoStep(ReplacementSize replacement = {});

	[[nodiscard]] int UndoActions() const noexcept;
	void SetUndoSavePoint(int action) noexcept;
	[[nodiscard]] int UndoSavePoint() const noexcept;
	void SetUndoDetach(int action) noexcept;
	[[nodiscard]] int UndoDetach() const noexcept;
	void SetUndoTentative(int action) noexcept;
	[[nodiscard]] int UndoTentative() const noexcept;
	void SetUndoCurrent(int action);
	[[nodiscard]] int UndoCurrent() const noexcept;
	[[nodiscard]] bool CanReplaceUndoHistory() const noexcept;
	void ReplaceUndoHistory(std::unique_ptr<UndoHistory> history, bool collectUndo);
	[[nodiscard]] int UndoActionType(int action) const noexcept;
	[[nodiscard]] Sci::Position UndoActionPosition(int action) const noexcept;
	[[nodiscard]] std::string_view UndoActionText(int action) const noexcept;
	void PushUndoActionType(int type, Sci::Position position);
	void ChangeLastUndoActionText(size_t length, const char *text);

	void ChangeHistorySet(bool set);
	[[nodiscard]] int EditionAt(Sci::Position pos) const noexcept;
	[[nodiscard]] Sci::Position EditionEndRun(Sci::Position pos) const noexcept;
	[[nodiscard]] unsigned int EditionDeletesAt(Sci::Position pos) const noexcept;
	[[nodiscard]] Sci::Position EditionNextDelete(Sci::Position pos) const noexcept;
};

}

#endif
