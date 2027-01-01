// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#pragma once

#include <list>

// A forward-only view of the original UTF-8 bytes. All access is on the editor
// apartment. Unchanged ranges borrow offsets, never pointers, from the pinned
// document. Inserts only split a range. Only deleted, unread bytes need a copy.
namespace winrt::WinUIEditor::implementation
{
	class SaveSnapshot final : public Scintilla::Internal::SnapshotObserver
	{
		using Document = Scintilla::Internal::Document;
		using Position = Sci::Position;
		using Batch = std::shared_ptr<const Scintilla::Internal::JoinedLines>;
		struct Range
		{
			Position start;
			Position length;
			std::unique_ptr<char[]> copy;
			Position consumed{};
			Batch batch{};
			bool joined{};
			bool Stored() const noexcept { return copy || batch; }
		};

		Document &_document;
		std::list<Range> _ranges;
		std::vector<char> _rendered;
		std::weak_ptr<const Scintilla::Internal::JoinedLines> _renderedBatch;
		Position _position{};
		Position _retained{};
		HRESULT _failure{S_OK};

		void SplitAt(Position point)
		{
			// Only borrowed ranges are ordered by current document offset.
			// A forward join usually splits the final borrowed range.
			for (auto it = _ranges.rbegin(); it != _ranges.rend(); ++it)
			{
				if (it->Stored() || point < it->start) continue;
				if (point == it->start) return;
				const auto left = point - it->start;
				if (left < it->length)
				{
					// Each replaced separator can cost two nodes even when
					// just one byte is retained. Bound metadata separately.
					constexpr size_t maximumRanges = 16 * 1024;
					if (_ranges.size() >= maximumRanges) throw_hresult(HRESULT_FROM_WIN32(ERROR_NOT_ENOUGH_QUOTA));
					auto &range = *it; // Inserting at base() changes what the reverse iterator refers to.
					_ranges.insert(it.base(), Range{point, range.length - left, {}});
					range.length = left;
				}
				// All earlier borrowed intervals end at or before this one.
				return;
			}
		}

		void ShiftFrom(Position point, Position delta) noexcept
		{
			for (auto it = _ranges.rbegin(); it != _ranges.rend(); ++it)
			{
				if (it->Stored()) continue;
				if (it->start < point) break;
				it->start += delta;
			}
		}

		void Preserve(Range &range)
		{
			// Bound transient memory even if a large select-all/delete races a slow disk.
			constexpr Position maximumRetained = 16 * 1024 * 1024;
			if (range.length > maximumRetained - _retained)
				throw_hresult(HRESULT_FROM_WIN32(ERROR_NOT_ENOUGH_QUOTA));
			range.copy = std::make_unique_for_overwrite<char[]>(static_cast<size_t>(range.length));
			_document.GetCharRange(range.copy.get(), range.start, range.length);
			_retained += range.length;
		}

	public:
		static constexpr Position EagerCopyBytes = 64 * 1024;

		explicit SaveSnapshot(Document &document) : _document(document)
		{
			const auto length = document.Length();
			if (length) _ranges.push_back({0, length, {}});
			if (length && length <= EagerCopyBytes) Preserve(_ranges.front());
			document.AddRef();
		}

		~SaveSnapshot() override
		{
			_document.Release();
		}

		bool ModificationInProgress() const noexcept { return _document.ModificationInProgress(); }

		Windows::Storage::Streams::IBuffer Read(int64_t offset, int32_t maximum, uint64_t length)
		{
			check_hresult(_failure);
			// Scintilla can publish a save-point event between changing its bytes and
			// delivering InsertText/DeleteText. Never advance the cursor in that gap.
			if (ModificationInProgress()) throw_hresult(E_ILLEGAL_METHOD_CALL);
			if (offset != _position || maximum <= 0) throw hresult_invalid_argument();
			const auto count = static_cast<uint32_t>(std::min<uint64_t>(maximum, length - offset));
			Windows::Storage::Streams::Buffer result{count};
			uint32_t written = 0;
			while (written < count)
			{
				if (_ranges.empty()) throw_hresult(E_UNEXPECTED);
				auto &range = _ranges.front();
				const auto take = std::min<Position>(count - written, range.length);
				if (range.batch)
				{
					// Undo deletes the joined form. Render only the block
					// currently being streamed, never borrow replay scratch.
					// Edits undone before the join can split one batch into
					// thousands of ranges. Reuse its bytes across those ranges
					// without pinning a consumed batch for the rest of the save.
					const bool render = range.joined && !range.batch->breaks.empty();
					if (render && !range.consumed && _renderedBatch.lock() != range.batch)
					{
						_rendered.resize(range.batch->original.size());
						range.batch->Render(_rendered.data());
						_renderedBatch = range.batch;
					}
					const auto bytes = render ? _rendered.data() :
						range.joined ? range.batch->replacement.data() : range.batch->original.data();
					memcpy(result.data() + written, bytes + range.start + range.consumed, static_cast<size_t>(take));
					range.consumed += take;
				}
				else if (range.copy)
				{
					memcpy(result.data() + written, range.copy.get() + range.consumed, static_cast<size_t>(take));
					range.consumed += take;
				}
				else
				{
					_document.GetCharRange(reinterpret_cast<char *>(result.data() + written), range.start, take);
					range.start += take;
				}
				range.length -= take;
				written += static_cast<uint32_t>(take);
				if (!range.length)
				{
					if (range.copy) _retained -= range.consumed;
					_ranges.pop_front();
				}
			}
			_position += count;
			result.Length(count);
			return result;
		}

		void Observe(const Scintilla::Internal::DocModification &change) noexcept override
		{
			using Scintilla::ModificationFlags;
			if (FAILED(_failure) || _ranges.empty()) return;
			try
			{
				const auto pos = change.position;
				const auto end = pos + change.length;
				if (FlagSet(change.modificationType, ModificationFlags::BeforeDelete))
				{
					SplitAt(pos);
					SplitAt(end);
					const auto batch = _document.DeletingJoin(change);
					for (auto it = _ranges.rbegin(); it != _ranges.rend(); ++it)
					{
						if (it->Stored()) continue;
						if (it->start < pos) break;
						if (it->start >= end) continue;
						if (batch)
						{
							it->batch = batch;
							it->start -= pos;
							it->joined = FlagSet(change.modificationType, ModificationFlags::Undo);
						}
						else Preserve(*it);
					}
				}
				else if (FlagSet(change.modificationType, ModificationFlags::InsertText))
				{
					// Offsets still describe the pre-insert view. No text is read here.
					SplitAt(pos);
					ShiftFrom(pos, change.length);
				}
				else if (FlagSet(change.modificationType, ModificationFlags::DeleteText))
				{
					ShiftFrom(end, -change.length);
				}
			}
			catch (...)
			{
				_failure = to_hresult();
				_ranges.clear();
			}
		}

		void Invalidate() noexcept override
		{
			_failure = HRESULT_FROM_WIN32(ERROR_RETRY);
			_ranges.clear();
		}
	};
}
