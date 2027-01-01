// Scintilla source code edit control
/** @file UndoHistory.h
 ** Manages undo for the document.
 **/
// Copyright 1998-2024 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#ifndef UNDOHISTORY_H
#define UNDOHISTORY_H
#include <functional>

namespace Scintilla::Internal {

// ScaledVector is a vector of unsigned integers that uses elements sized to hold the largest value.
// Thus, if an undo history only contains short insertions and deletions the lengths vector may
// only use 2 bytes or even 1 byte for each length.
// This saves much memory often reducing by 50% for 32-bit builds and 75% for 64-bit builds.

struct SizeMax {
	size_t size = 1;
	size_t maxValue = UINT8_MAX;
};

class ScaledVector {
	SizeMax element;
	std::vector<uint8_t> bytes;
public:
	[[nodiscard]] size_t Size() const noexcept;
	[[nodiscard]] size_t ValueAt(size_t index) const noexcept;
	[[nodiscard]] intptr_t SignedValueAt(size_t index) const noexcept;
	void Reserve(size_t count, size_t value);
	void SetValueAt(size_t index, size_t value);
	void ClearValueAt(size_t index) noexcept;
	void Clear() noexcept;
	void Truncate(size_t length) noexcept;
	void ReSize(size_t length);
	void PushBack();

	// For testing
	[[nodiscard]] size_t SizeInBytes() const noexcept;
	[[nodiscard]] bool NeedsGrowth(size_t count, size_t value) const noexcept {
		return value > element.maxValue || count > bytes.capacity() / element.size;
	}
	void CopyFrom(const ScaledVector &other, size_t count, const std::function<void()> &check);
	[[nodiscard]] size_t PrefixBytes(size_t count) const noexcept { return count * element.size; }
};

struct JoinedLines;

class UndoActionType {
public:
	ActionType at : 4;
	bool mayCoalesce : 1;
	bool joined : 1 = false;
	UndoActionType() noexcept;
};

struct UndoActions {
	std::vector<UndoActionType> types;
	ScaledVector positions;
	ScaledVector lengths;

	UndoActions() noexcept;
	void Truncate(size_t length) noexcept;
	void PushBack();
	void Clear() noexcept;
	[[nodiscard]] intptr_t SSize() const noexcept;
	void Create(size_t index, ActionType at_, Sci::Position position_, Sci::Position lenData_, bool mayCoalesce_);
	[[nodiscard]] bool AtStart(size_t index) const noexcept;
	[[nodiscard]] size_t StoredLength(size_t index) const noexcept {
		return types[index].joined ? 0 : lengths.ValueAt(index);
	}
	[[nodiscard]] size_t LengthTo(size_t index) const noexcept;
	[[nodiscard]] Sci::Position Position(int action) const noexcept;
	[[nodiscard]] Sci::Position Length(int action) const noexcept;
};

class ScrapStack {
	std::string stack;
	size_t current = 0;
public:
	void Clear() noexcept;
	void Reserve(size_t extra);
	const char *Push(const char *text, size_t length);
	void SetCurrent(size_t position) noexcept;
	[[nodiscard]] size_t CurrentOffset() const noexcept { return current; }
	void Truncate(size_t size) noexcept { stack.resize(size); current = size; }
	void MoveForward(size_t length) noexcept;
	void MoveBack(size_t length) noexcept;
	[[nodiscard]] const char *CurrentText() const noexcept;
	[[nodiscard]] const char *TextAt(size_t position) const noexcept;
	void CopyFrom(const ScrapStack &other, const std::function<void()> &check, size_t extraBytes);
	[[nodiscard]] size_t MemoryUsage() const noexcept { return stack.size(); }
	[[nodiscard]] bool NeedsGrowth(size_t extra) const noexcept { return extra > stack.capacity() - current; }
};

constexpr int coalesceFlag = 0x100;

/**
 *
 */
class UndoHistory {
	UndoActions actions;
	int currentAction = 0;
	int undoSequenceDepth = 0;
	int savePoint = 0;
	int tentativePoint = -1;
	std::optional<int> detach;	// Never set if savePoint set (>= 0)
	std::unique_ptr<ScrapStack> scraps;
	struct actPos { int act; size_t position; };
	std::optional<actPos> memory;
	// Only large joins have entries here. Ordinary edits still use the
	// contiguous scrap stack. A query during replay must not clobber the
	// data pointer currently being dispatched to document observers.
	struct JoinedAction {
		int index;
		std::shared_ptr<const JoinedLines> lines;
	};
	std::vector<JoinedAction> joins;
	struct JoinBuffer {
		std::vector<char> text;
		int index = -1;
	};
	mutable JoinBuffer replay;
	JoinBuffer query;
	[[nodiscard]] const char *JoinedText(int action, JoinBuffer &buffer) const noexcept;
	void TruncateJoins(int count, bool keepBuffers = false) noexcept;

	[[nodiscard]] int PreviousAction() const noexcept;

public:
	// A checkpoint is valid only for appending at the tip. Editing a
	// branch with Redo entries needs an independent history instead.
	struct AppendMark {
		int action;
		int save;
		std::optional<int> detached;
		size_t payload;
		bool coalesce;
	};
	[[nodiscard]] bool PrepareAppendOffThread(size_t extra, size_t addedActions, size_t position, size_t length) const noexcept {
		const size_t count = currentAction + addedActions;
		return CanRedo() || (scraps->CurrentOffset() > 256 * 1024 && scraps->NeedsGrowth(extra)) ||
			(currentAction > 32768 && (count > actions.types.capacity() ||
				actions.positions.NeedsGrowth(count, position) || actions.lengths.NeedsGrowth(count, length)));
	}
	void ReserveReplacement(size_t position, size_t removed, size_t inserted);
	void ReserveJoin(size_t position, size_t removed, size_t inserted, bool needsReplay);
	[[nodiscard]] const std::shared_ptr<const JoinedLines> &JoinAt(int action) const noexcept;
	[[nodiscard]] AppendMark MarkAppend() const noexcept;
	void RollBackAppend(AppendMark mark) noexcept;

	UndoHistory();
	~UndoHistory() noexcept;
	std::unique_ptr<UndoHistory> Clone(const std::function<void()> &check = {}, size_t appendBytes = 0) const;
	[[nodiscard]] size_t MemoryUsage(bool forAppend = false) const noexcept;

	const char *AppendAction(ActionType at, Sci::Position position, const char *data, Sci::Position lengthData, bool &startSequence, bool mayCoalesce=true,
		const std::shared_ptr<const JoinedLines> &join = {});

	void BeginUndoAction(bool mayCoalesce=false) noexcept;
	void EndUndoAction() noexcept;
	[[nodiscard]] int UndoSequenceDepth() const noexcept;
	[[nodiscard]] bool AfterUndoSequenceStart() const noexcept;
	void DropUndoSequence() noexcept;
	void DeleteUndoHistory() noexcept;

	[[nodiscard]] int Actions() const noexcept;

	/// The save point is a marker in the undo stack where the container has stated that
	/// the buffer was saved. Undo and redo can move over the save point.
	void SetSavePoint(int action) noexcept;
	[[nodiscard]] int SavePoint() const noexcept;
	void SetSavePoint() noexcept;
	[[nodiscard]] bool IsSavePoint() const noexcept;
	[[nodiscard]] bool BeforeSavePoint() const noexcept;
	[[nodiscard]] bool PreviousBeforeSavePoint() const noexcept;
	[[nodiscard]] bool BeforeReachableSavePoint() const noexcept;
	[[nodiscard]] bool AfterSavePoint() const noexcept;

	/// The detach point is the last action that was before an inaccessible missing save point.
	void SetDetachPoint(int action) noexcept;
	[[nodiscard]] int DetachPoint() const noexcept;
	[[nodiscard]] bool AfterDetachPoint() const noexcept;
	[[nodiscard]] bool AfterOrAtDetachPoint() const noexcept;

	[[nodiscard]] intptr_t Delta(int action) const noexcept;
	[[nodiscard]] bool Validate(intptr_t lengthDocument) const noexcept;
	void SetCurrent(int action, intptr_t lengthDocument);
	[[nodiscard]] int Current() const noexcept;
	[[nodiscard]] int Type(int action) const noexcept;
	[[nodiscard]] Sci::Position Position(int action) const noexcept;
	[[nodiscard]] Sci::Position Length(int action) const noexcept;
	[[nodiscard]] std::string_view Text(int action) noexcept;
	void PushUndoActionType(int type, Sci::Position position);
	void ChangeLastUndoActionText(size_t length, const char *text);
	// Streaming import appends bounded chunks to a detached history candidate.
	void AppendLastUndoActionText(std::string_view text);
	void ShareImportedReplacement();

	// Tentative actions are used for input composition so that it can be undone cleanly
	void SetTentative(int action) noexcept;
	[[nodiscard]] int TentativePoint() const noexcept;
	void TentativeStart() noexcept;
	void TentativeCommit() noexcept;
	[[nodiscard]] bool TentativeActive() const noexcept;
	[[nodiscard]] int TentativeSteps() const noexcept;

	/// To perform an undo, StartUndo is called to retrieve the number of steps, then UndoStep is
	/// called that many times. Similarly for redo.
	[[nodiscard]] bool CanUndo() const noexcept;
	[[nodiscard]] int StartUndo() const noexcept;
	[[nodiscard]] Action ReplayStep(bool redo, int step, ptrdiff_t &offset) const noexcept;
	[[nodiscard]] Action GetUndoStep() const noexcept;
	void CompletedUndoStep() noexcept;
	[[nodiscard]] bool CanRedo() const noexcept;
	[[nodiscard]] int StartRedo() const noexcept;
	[[nodiscard]] Action GetRedoStep() const noexcept;
	void CompletedRedoStep() noexcept;
};

}

#endif
