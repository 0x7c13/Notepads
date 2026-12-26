// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#pragma once

#include <atomic>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
#include <limits>
#include <list>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>
#include <unordered_map>
#include <wrl/client.h>
#include "NativeUiTrace.h"

namespace Scintilla::Internal {

DirectWritePrefixLayouts *PaintPrefixes(Surface *surface) noexcept;

// Workers own immutable snapshots, never windows, surfaces or live documents.
// Copying and Ready jobs hold no execution permit. The same pumps retire
// cancelled and adopted storage, including the final UI reference to a job.
class DirectWriteLineLayoutService final : public IBackgroundLineService {
	using Format = Microsoft::WRL::ComPtr<IDWriteTextFormat>;
	using Factory = Microsoft::WRL::ComPtr<IDWriteFactory>;
	using Typography = Microsoft::WRL::ComPtr<IDWriteTypography>;
	using FormatOf = IDWriteTextFormat *(*)(const Font *);
	using Measure = HRESULT (*)(IDWriteFactory *, IDWriteTextFormat *, IDWriteTypography *,
		std::string_view, XYPOSITION *, DirectWritePrefixLayouts *);
	static constexpr unsigned NormalWorkers = 3;
	// A third bounded paragraph can run on larger machines. Reserve one
	// pump for previews even when DirectWrite cannot yield in all three.
	static constexpr unsigned MaximumWorkers = NormalWorkers + 1;
	static unsigned ParagraphLimit() noexcept {
		// CanPreparePlainParagraph already bounds every input to 1 MiB.
		static const unsigned limit = std::thread::hardware_concurrency() >= 6 ? 3U : 2U;
		return limit;
	}
	static constexpr size_t MaximumCacheBytes = 32 * 1024 * 1024;
	static constexpr size_t MaximumPendingBytes = 256 * 1024 * 1024;
	static constexpr size_t ChunkBytes = 64 * 1024;
	static constexpr unsigned PreviewSegmentLimit = 128;
	// Numeric pair caching can split one record into many tiny segments.
	// Allow a bounded extension for short previews, keeping the original
	// byte budget and the same boundaries as full measurement.
	static constexpr unsigned ShortPreviewSegmentLimit = 1024;
	static constexpr size_t ShortPreviewBytes = 4096;
	static constexpr unsigned FullSegmentLimit = 64;
	static inline std::atomic<unsigned> activeWorkers{};
	static inline std::atomic<size_t> pendingBytes{};
	// DirectWrite retains and temporarily allocates more than the line arrays.
	// Bound complete paragraphs awaiting publication separately from snapshots.
	static inline std::atomic<unsigned> pendingParagraphs{};
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	static inline std::atomic<bool> pausedWorkers{};
	static inline std::atomic<unsigned> failedFullJobs{};
#endif

	enum class Priority { None, Paint, High, Low };
	struct Task {
		// The UI's initial reference and queue/pump references are separate.
		// Intrusive nodes make cancellation and reference transfer allocation-free.
		std::atomic<unsigned> references{1};
		HMODULE library{};
		Task *next{};
		Priority queued = Priority::None; // Scheduler mutex.
		bool running = false;            // Scheduler mutex.
		Task() {
			if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
				reinterpret_cast<LPCWSTR>(&Pump), &library))
				winrt::throw_last_error();
			++winrt::get_module_lock();
		}
		virtual ~Task() noexcept {
			if (library) FreeLibrary(library);
			--winrt::get_module_lock();
		}
		void AddRef() noexcept { references.fetch_add(1, std::memory_order_relaxed); }
		void Release() noexcept {
			if (references.fetch_sub(1, std::memory_order_acq_rel) != 1) return;
			delete this;
		}
		virtual void Execute() = 0;
		virtual Priority Pending() const noexcept = 0;
		virtual void Fail() noexcept = 0;
	};

	struct Scheduler {
		struct Slot {
			PTP_WORK work{};
			Task *lease{};
			bool busy = false;
		};
		std::mutex mutex;
		std::array<Slot, MaximumWorkers> slots{};
		struct List { Task *first{}, *last{}; };
		List paint, high, low;
		unsigned paintBurst = 0;
		List &Tasks(Priority priority) noexcept {
			return priority == Priority::Paint ? paint : priority == Priority::High ? high : low;
		}
		~Scheduler() noexcept {
			// Every queued/waiting/result task pins this DLL, and callbacks
			// defer their final pin release until returning. Unloading cannot
			// overlap live work or a paused queue.
			for (auto &slot : slots)
				if (slot.work) CloseThreadpoolWork(slot.work);
		}
		void Initialize() {
			std::lock_guard guard(mutex);
			if (slots[0].work) return;
			for (auto &slot : slots) {
				slot.work = CreateThreadpoolWork(Pump, &slot, nullptr);
				if (!slot.work) {
					const auto error = GetLastError();
					for (auto &created : slots) {
						if (created.work) CloseThreadpoolWork(created.work);
						created.work = nullptr;
					}
					winrt::throw_hresult(HRESULT_FROM_WIN32(error ? error : ERROR_NOT_ENOUGH_MEMORY));
				}
			}
		}
		void Push(Task *task, Priority priority) noexcept {
			auto &[first, last] = Tasks(priority);
			task->next = nullptr;
			task->queued = priority;
			if (last) last->next = task;
			else first = task;
			last = task;
		}
		void Remove(Task *task) noexcept {
			auto &[first, last] = Tasks(task->queued);
			Task *previous = nullptr;
			for (auto *current = first; current; current = current->next) {
				if (current == task) {
					if (previous) previous->next = current->next;
					else first = current->next;
					if (last == current) last = previous;
					task->next = nullptr;
					task->queued = Priority::None;
					return;
				}
				previous = current;
			}
		}
		static bool FullPaused() noexcept {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			return pausedWorkers.load(std::memory_order_acquire);
#else
			return false;
#endif
		}
		Task *FirstRunnable() const noexcept {
			// A large evicted paragraph can take longer to release than a
			// viewport takes to preview. Bound overtaking so cleanup progresses.
			if (paint.first && (!high.first || paintBurst < 32)) return paint.first;
			return high.first ? high.first : (!FullPaused() ? low.first : nullptr);
		}
		Task *Pop() noexcept {
			auto *task = FirstRunnable();
			if (task) {
				paintBurst = task == paint.first && high.first ? paintBurst + 1 : 0;
				Remove(task);
				task->running = true;
			}
			return task;
		}
		void Queue(Task *task, Priority priority) noexcept {
			if (task->queued != Priority::None) {
				if (priority == Priority::High && task->queued == Priority::Low) {
					Remove(task);
					Push(task, priority);
				}
			} else if (!task->running) {
				task->AddRef();
				Push(task, priority);
			}
		}
		bool Enabled(const Slot &slot) const noexcept {
			return &slot != &slots.back() || pendingParagraphs.load(std::memory_order_relaxed) >= NormalWorkers;
		}
		void Kick() noexcept {
			// Created work handles make submission allocation-free, including
			// the destructor/cancellation path.
			for (auto &slot : slots) {
				if (!Enabled(slot)) break;
				auto *first = FirstRunnable();
				if (!first) break;
				if (slot.busy) continue;
				first->AddRef();
				slot.lease = first;
				slot.busy = true;
				activeWorkers.fetch_add(1, std::memory_order_release);
				SubmitThreadpoolWork(slot.work);
			}
		}
	};
	static Scheduler &Queue() {
		static Scheduler scheduler;
		return scheduler;
	}
	static void Enqueue(Task *task, Priority priority, bool transferInitial = false) noexcept {
		auto &scheduler = Queue();
		std::lock_guard guard(scheduler.mutex);
		scheduler.Queue(task, priority);
		// Transfer under the queue lock. Releasing this after unlocking would
		// let a fast worker drop its reference first and leak the final UI ref.
		if (transferInitial)
			task->references.fetch_sub(1, std::memory_order_acq_rel);
		scheduler.Kick();
	}
	static void CALLBACK Pump(PTP_CALLBACK_INSTANCE instance, void *parameter, PTP_WORK) noexcept {
		auto &slot = *static_cast<Scheduler::Slot *>(parameter);
		auto &scheduler = Queue();
		Task *lease;
		{
			std::lock_guard guard(scheduler.mutex);
			lease = std::exchange(slot.lease, nullptr);
		}
		// The slot lease pins the DLL until this separate callback pin exists.
		// Register one completion action per callback, rather than one per task:
		// a callback can drain and destroy many independently pinned tasks.
		HMODULE callbackLibrary{};
		if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
			reinterpret_cast<LPCWSTR>(&Pump), &callbackLibrary))
			std::terminate(); // A live, independently pinned callback must remain loadable.
		FreeLibraryWhenCallbackReturns(instance, callbackLibrary);
		(void)CallbackMayRunLong(instance);
		const auto initialized = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
		// The callback now owns an independent DLL pin. Its launch lease must
		// not retain the first completed job's allocation charge for the rest
		// of a long-running queue.
		if (lease) lease->Release();
		for (;;) {
			Task *task;
			{
				std::lock_guard guard(scheduler.mutex);
				task = scheduler.Enabled(slot) ? scheduler.Pop() : nullptr;
				if (!task) {
					slot.busy = false;
					activeWorkers.fetch_sub(1, std::memory_order_release);
					break;
				}
			}
			if (SUCCEEDED(initialized)) {
				try { task->Execute(); } catch (...) { task->Fail(); }
			} else {
				task->Fail();
			}
			bool release = false;
			{
				std::lock_guard guard(scheduler.mutex);
				task->running = false;
				const auto priority = task->Pending();
				if (priority != Priority::None)
					scheduler.Push(task, priority); // Transfer the current queue reference.
				else
					release = true;
				scheduler.Kick();
			}
			if (release) task->Release();
		}
		if (SUCCEEDED(initialized)) CoUninitialize();
	}

	struct RetiredGeometry final : Task {
		BackgroundLineGeometry geometry;
		explicit RetiredGeometry(BackgroundLineGeometry geometry_) : geometry(std::move(geometry_)) {}
		void Execute() override {}
		Priority Pending() const noexcept override { return Priority::None; }
		void Fail() noexcept override {}
	};
	static void RetireStorage(BackgroundLineGeometry geometry) noexcept {
		if (!geometry.chars && !geometry.styles && !geometry.positions && !geometry.paragraph && geometry.segments.empty()) return;
		try {
			Queue().Initialize();
			auto *task = new RetiredGeometry(std::move(geometry));
			Enqueue(task, Priority::High, true);
		} catch (...) {
			// Only a failure to allocate the small retirement node falls back
			// to immediate reclamation. Never leak storage on an OOM path.
		}
	}

	struct Key {
		IDWriteTextFormat *format;
		std::string_view text;
		bool operator==(const Key &) const noexcept = default;
	};
	struct Hash {
		size_t operator()(const Key &key) const noexcept {
			return std::hash<std::string_view>{}(key.text) ^
				(std::hash<IDWriteTextFormat *>{}(key.format) << 1);
		}
	};
	struct Entry {
		Format format;
		std::string text;
		std::vector<float> widths;
		size_t charge = 0;
	};
	struct Cache final : Task {
		std::mutex mutex;
		std::list<Entry> entries;
		std::unordered_map<Key, std::list<Entry>::iterator, Hash> index;
		size_t bytes = 0;
		void Execute() override {}
		Priority Pending() const noexcept override { return Priority::None; }
		void Fail() noexcept override {}
		bool Get(IDWriteTextFormat *format, std::string_view text, float *widths) {
			std::lock_guard guard(mutex);
			const auto found = index.find({format, text});
			if (found == index.end()) return false;
			const auto entry = found->second;
			std::copy(entry->widths.begin(), entry->widths.end(), widths);
			entries.splice(entries.begin(), entries, entry);
			return true;
		}
		void Put(IDWriteTextFormat *format, std::string_view text, const float *widths) noexcept {
			try {
				Entry entry;
				entry.format = format;
				entry.text = text;
				entry.widths.assign(widths, widths + text.size());
				entry.charge = entry.text.capacity() + entry.widths.capacity() * sizeof(float) +
					sizeof(Entry) + sizeof(Key) + 6 * sizeof(void *);
				std::lock_guard guard(mutex);
				if (index.find({format, text}) != index.end()) return;
				while (bytes + entry.charge > MaximumCacheBytes && !entries.empty()) {
					const auto &victim = entries.back();
					index.erase({victim.format.Get(), victim.text});
					bytes -= victim.charge;
					entries.pop_back();
				}
				entries.push_front(std::move(entry));
				try {
					index.emplace(Key{format, entries.front().text}, entries.begin());
				} catch (...) {
					entries.pop_front();
					return;
				}
				bytes += entries.front().charge;
			} catch (...) {
				// Cache admission is optional after a successful measurement.
			}
		}
	};
	static void RetireCache(Cache *cache) noexcept { Enqueue(cache, Priority::High, true); }

	enum class State { Preparing, Copying, Validating, Previewing, Measuring, AwaitingParagraph, Paragraph, Ready, Consumed, Ineligible, Failed };
	struct Payload final : Task {
		std::atomic<State> state{State::Preparing};
		std::atomic<bool> cancelled{};
		std::atomic<bool> previewReady{};
		Factory factory;
		Format format;
		Typography typography;
		std::shared_ptr<Cache> cache;
		BackgroundLineRequest request;
		BackgroundLineGeometry geometry, preview;
		Measure measure{};
		std::unique_ptr<DirectWritePrefixLayouts> measuredLayouts;
		FontMeasurements measurements;
		size_t charge{};
		size_t prepared{}, validated{}, measured{};
		XYPOSITION measuredWidth = 0;
		enum class FullPhase { Prefault, Measure, Convert } fullPhase = FullPhase::Prefault;
		size_t positionsPrepared{}, converted{};
		XYPOSITION convertedPosition = 0;
		std::array<bool, 256> representationLead{};
		bool needsParagraph = false;
		bool paragraphSlot = false;
		std::vector<float> prefixWidths;
		std::vector<TextSegment> prefixSegments;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		std::atomic<uint64_t> fullStartedQpc{};
		uint64_t traceGeneration =
			::Notepads::Editor::Diagnostics::UiTrace::activeGeneration.load(std::memory_order_acquire);
#endif
		void ReleaseParagraphSlot() noexcept {
			if (std::exchange(paragraphSlot, false))
				pendingParagraphs.fetch_sub(1, std::memory_order_release);
		}
		~Payload() noexcept override {
			geometry.paragraph.reset();
			ReleaseParagraphSlot();
			pendingBytes.fetch_sub(charge, std::memory_order_release);
		}
		Priority Pending() const noexcept override {
			if (cancelled.load(std::memory_order_acquire)) return Priority::None;
			switch (state.load(std::memory_order_acquire)) {
			case State::Preparing:
			case State::Validating:
			case State::Paragraph:
			case State::Previewing: return Priority::High;
			case State::Measuring: return Priority::Low;
			default: return Priority::None;
			}
		}
		void Fail() noexcept override { state.store(State::Failed, std::memory_order_release); }
		void Prepare() {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			::Notepads::Editor::Diagnostics::UiTrace::BackgroundScope trace{
				traceGeneration, ::Notepads::Editor::Diagnostics::UiTrace::Phase::LayoutStorageAllocate};
#endif
			const size_t inputCapacity = request.capacity - 1;
			if (!geometry.chars) {
				geometry.capacity = request.capacity;
				geometry.length = static_cast<int>(request.length);
				geometry.chars = std::make_unique_for_overwrite<char[]>(inputCapacity);
				geometry.styles = std::make_unique_for_overwrite<unsigned char[]>(inputCapacity);
				if (request.representationKeys) {
					for (const auto key : *request.representationKeys) {
						auto lead = key;
						while (lead > 0xff) lead >>= 8;
						// Invalid single-byte high representations cannot match
						// a validated multi-byte UTF-8 scalar.
						if (key > 0xff || lead < 0x80)
							representationLead[lead] = true;
					}
				}
			}
			const auto count = std::min(ChunkBytes, inputCapacity - prepared);
			std::memset(geometry.chars.get() + prepared, 0, count);
			std::memset(geometry.styles.get() + prepared, request.style, count);
			prepared += count;
			if (prepared == inputCapacity) {
				geometry.chars[request.length] = 0;
				geometry.styles[request.length] = request.endStyle;
				state.store(State::Copying, std::memory_order_release);
			}
		}
		void Validate() {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			::Notepads::Editor::Diagnostics::UiTrace::BackgroundScope trace{
				traceGeneration, ::Notepads::Editor::Diagnostics::UiTrace::Phase::WorkerValidatePreview};
#endif
			const auto text = std::string_view(geometry.chars.get(), request.length);
			const auto start = validated;
			const auto limit = std::min(text.size(), start + ChunkBytes);
			bool nonASCII = false;
			while (validated < limit) {
				const auto ch = static_cast<unsigned char>(text[validated]);
				if (ch < 0x20 || ch == 0x7f) {
					state.store(State::Ineligible, std::memory_order_release);
					return;
				}
				size_t count = 1;
				if (!UTF8IsAscii(ch)) {
					const auto classified = UTF8Classify(text.data() + validated, text.size() - validated);
					if (classified & UTF8MaskInvalid) {
						state.store(State::Ineligible, std::memory_order_release);
						return;
					}
					count = classified & UTF8MaskWidth;
					nonASCII = true;
				}
				if (representationLead[ch] && request.representationKeys) {
					unsigned int key = 0;
					for (size_t i = 0; i < count; ++i)
						key = (key << 8) | static_cast<unsigned char>(text[validated + i]);
					if (std::binary_search(request.representationKeys->begin(),
						request.representationKeys->end(), key)) {
						state.store(State::Ineligible, std::memory_order_release);
						return;
					}
				}
				validated += count;
			}
			if (request.hasStyles && !std::all_of(geometry.styles.get() + start,
				geometry.styles.get() + validated, [this](unsigned char value) { return value == request.style; })) {
				state.store(State::Ineligible, std::memory_order_release);
				return;
			}
			// NeedsLayout ORs per-scalar properties. Chunks end at a validated
			// UTF-8 boundary, preserving the full-line eligibility decision.
			if (!needsParagraph && nonASCII && request.bidirectional &&
				DirectWriteParagraph::NeedsLayout(text.substr(start, validated - start))) {
				if (request.paragraphMetrics.lineHeight <= 0) {
					state.store(State::Ineligible, std::memory_order_release);
					return;
				}
				needsParagraph = true;
			}
			if (validated == text.size()) {
				// Claim a free slot before publishing AwaitingParagraph. Once
				// published, only the UI may retry admission for this payload.
				const auto nextState = !needsParagraph ? State::Previewing :
					ReserveParagraph() ? State::Paragraph : State::AwaitingParagraph;
				state.store(nextState, std::memory_order_release);
			}
		}
		bool ReserveParagraph() noexcept {
			auto count = pendingParagraphs.load(std::memory_order_relaxed);
			const auto limit = ParagraphLimit();
			while (count < limit) {
				if (pendingParagraphs.compare_exchange_weak(count, count + 1,
					std::memory_order_acq_rel, std::memory_order_relaxed)) {
					paragraphSlot = true;
					return true;
				}
			}
			return false;
		}
		void BuildParagraph() {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			::Notepads::Editor::Diagnostics::UiTrace::BackgroundScope trace{
				traceGeneration, ::Notepads::Editor::Diagnostics::UiTrace::Phase::WorkerParagraph};
#endif
			const auto text = std::string_view(geometry.chars.get(), request.length);
			const std::array fonts{ParagraphFontRun{0, text.size(), format.Get()}};
			const auto metrics = request.paragraphMetrics;
			const ParagraphOptions options{static_cast<float>(LineLayout::wrapWidthInfinite),
				metrics.lineHeight, metrics.baseline, metrics.tabWidth,
				false, ParagraphWrap::None, 0, metrics.trailingPadding};
			auto paragraph = std::make_shared<DirectWriteParagraph>(factory.Get(), text, format.Get(), fonts,
				std::span<const ParagraphRepresentation>{}, options, nullptr, &cancelled);
			if (cancelled.load(std::memory_order_acquire)) return;
			winrt::check_hresult(paragraph->Status());
			geometry.positions = std::make_unique<float[]>(request.capacity);
			winrt::check_hresult(paragraph->WriteLogicalPositions(
				{geometry.positions.get(), request.length + 1}, geometry.mean));
			geometry.width = paragraph->WidthIncludingPadding();
			geometry.paragraph = std::move(paragraph);
			geometry.paragraphMetrics = metrics;
			state.store(State::Ready, std::memory_order_release);
		}
		bool MeasureSegment(std::string_view text, float *widths) {
			if (text == " ") {
				widths[0] = static_cast<float>(measurements.spaceWidth);
			} else if (measurements.monospaceASCII &&
				std::all_of(text.begin(), text.end(), [](unsigned char ch) { return ch >= ' ' && ch <= '~'; })) {
				XYPOSITION previous = 0;
				for (size_t byte = 0; byte < text.size(); ++byte) {
					const auto position = measurements.monospaceCharacterWidth * static_cast<XYPOSITION>(byte + 1);
					widths[byte] = static_cast<float>(position - previous);
					previous = position;
				}
			} else if (request.drawingOnly || !cache->Get(format.Get(), text, widths)) {
				std::array<XYPOSITION, lengthStartSubdivision> scratch{};
				if (FAILED(measure(factory.Get(), format.Get(), typography.Get(), text, scratch.data(), measuredLayouts.get())))
					return false;
				widths[0] = static_cast<float>(scratch[0]);
				for (size_t byte = 1; byte < text.size(); ++byte)
					widths[byte] = static_cast<float>(scratch[byte] - scratch[byte - 1]);
				if (!request.drawingOnly) cache->Put(format.Get(), text, widths);
			}
			return true;
		}
		static void ConvertPositions(BackgroundLineGeometry &result, XYPOSITION totalWidth) noexcept {
			const auto length = static_cast<size_t>(result.length);
			result.mean = totalWidth / static_cast<XYPOSITION>(length ? length : 1);
			XYPOSITION position = 0;
			for (size_t byte = 0; byte < length; ++byte) {
				const auto advance = result.positions[byte];
				result.positions[byte] = static_cast<float>(position - result.mean * byte);
				position += advance;
			}
			result.positions[length] = static_cast<float>(position - result.mean * length);
			result.width = result.positions[length] + result.mean * length;
			const auto above = std::ceil(result.width);
			if (above - result.width < 0.00001) result.width = above;
		}
		void Preview() {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			::Notepads::Editor::Diagnostics::UiTrace::BackgroundScope trace{
				traceGeneration, ::Notepads::Editor::Diagnostics::UiTrace::Phase::WorkerValidatePreview};
#endif
			typography = CreateTextTypography(factory.Get());
			if (!typography) {
				Fail();
				return;
			}
			const bool prefixOnly = !request.prefixOnly.empty();
			// Only one-shot jobs can transfer their layouts. A full job
			// continues measuring after it has published its preview.
			if (prefixOnly)
				measuredLayouts.reset(new (std::nothrow) DirectWritePrefixLayouts(factory.Get(), 8));
			const auto text = prefixOnly ? std::string_view(request.prefixOnly) :
				std::string_view(geometry.chars.get(), request.length);
			prefixWidths.reserve(prefixOnly ? text.size() : PreviewSegmentLimit * BreakFinder::lengthEachSubdivision);
			if (!request.drawingOnly)
				prefixSegments.reserve(prefixOnly ? BackgroundLineRequest::prefixSegmentLimit : PreviewSegmentLimit);
			// The same real-byte tail must also cover shallow pans within the
			// requested overscan, not just the viewport at snapshot creation.
			const auto guardedRight = std::max(request.previewRight, request.previewTarget);
			size_t lastBefore = 0;
			for (unsigned segment = 0; segment < ShortPreviewSegmentLimit && measured < text.size(); ++segment) {
				if (segment >= PreviewSegmentLimit && measured >= ShortPreviewBytes) break;
				if (cancelled.load(std::memory_order_acquire)) return;
				const auto remaining = text.substr(measured);
				if (prefixOnly && (segment >= BackgroundLineRequest::prefixSegmentLimit ||
					remaining.size() <= BreakFinder::lengthEachSubdivision)) break;
				const auto count = remaining.size() <= BreakFinder::lengthEachSubdivision ? remaining.size() :
					SafeSegmentUtf8(remaining.substr(0, BreakFinder::lengthEachSubdivision));
				if (!count) {
					Fail();
					return;
				}
				const auto offset = measured;
				prefixWidths.resize(measured + count);
				if (!MeasureSegment(remaining.substr(0, count), prefixWidths.data() + measured)) {
					Fail();
					return;
				}
				if (!request.drawingOnly)
					prefixSegments.emplace_back(static_cast<int>(offset), static_cast<int>(count));
				for (size_t byte = 0; byte < count; ++byte) {
					if (measuredWidth <= guardedRight) lastBefore = offset + byte;
					measuredWidth += prefixWidths[offset + byte];
				}
				measured += count;
				if (measuredWidth <= guardedRight) lastBefore = measured;
				const auto minimumBytes = std::min(text.size(),
					lastBefore + lengthStartSubdivision + UTF8MaxBytes + 4);
				if (measuredWidth >= request.previewTarget && (prefixOnly || measured >= minimumBytes)) break;
			}
			const auto safeTail = measured - lastBefore >= lengthStartSubdivision + UTF8MaxBytes;
			// Keep complete one-shot segments for a narrower viewport. The
			// UI checks coverage before drawing, as for its own measurements.
			if (request.drawingOnly) {
				// TakePreview transfers only the shaped segments. The UI keeps
				// its original geometry even on a partial or missed handoff.
				previewReady.store(true, std::memory_order_release);
			} else if (prefixOnly ? measured != 0 : measuredWidth >= request.previewTarget && safeTail) {
				preview.length = static_cast<int>(measured);
				preview.capacity = measured + 2;
				preview.chars = std::make_unique_for_overwrite<char[]>(measured + 1);
				preview.styles = std::make_unique_for_overwrite<unsigned char[]>(measured + 1);
				preview.positions = std::make_unique_for_overwrite<float[]>(measured + 2);
				std::copy_n(text.data(), measured, preview.chars.get());
				std::fill_n(preview.styles.get(), measured + 1, request.style);
				std::copy(prefixWidths.begin(), prefixWidths.end(), preview.positions.get());
				preview.chars[measured] = 0;
				preview.positions[measured + 1] = 0;
				preview.segments = prefixSegments;
				ConvertPositions(preview, measuredWidth);
				previewReady.store(true, std::memory_order_release);
			} else if (prefixOnly) {
				state.store(State::Ineligible, std::memory_order_release);
				return;
			}
			state.store(prefixOnly ? State::Consumed : State::Measuring, std::memory_order_release);
		}
		void Full() {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			const bool firstFull = !fullStartedQpc.load(std::memory_order_relaxed);
			if (firstFull) {
				uint64_t started{};
				if (::Notepads::Editor::Diagnostics::UiTrace::Tick(started))
					fullStartedQpc.store(started, std::memory_order_release);
			}
			::Notepads::Editor::Diagnostics::UiTrace::BackgroundScope trace{
				traceGeneration, ::Notepads::Editor::Diagnostics::UiTrace::Phase::WorkerMeasure};
			if (firstFull) {
				auto failures = failedFullJobs.load(std::memory_order_acquire);
				while (failures && !failedFullJobs.compare_exchange_weak(failures, failures - 1,
					std::memory_order_acq_rel, std::memory_order_acquire)) {}
				if (failures) {
					Fail();
					return;
				}
			}
#endif
			const auto text = std::string_view(geometry.chars.get(), request.length);
			if (fullPhase == FullPhase::Prefault) {
				if (!geometry.positions) {
					geometry.positions = std::make_unique_for_overwrite<float[]>(request.capacity);
					geometry.segments.reserve(text.size() / 80 + 1);
				}
				const auto count = std::min(ChunkBytes / sizeof(float), request.capacity - positionsPrepared);
				std::fill_n(geometry.positions.get() + positionsPrepared, count, 0.0f);
				positionsPrepared += count;
				if (positionsPrepared == request.capacity) {
					std::copy(prefixWidths.begin(), prefixWidths.end(), geometry.positions.get());
					geometry.segments = prefixSegments;
					fullPhase = FullPhase::Measure;
				}
				return;
			}
			if (fullPhase == FullPhase::Measure) {
				for (unsigned segment = 0; segment < FullSegmentLimit && measured < text.size(); ++segment) {
					if (cancelled.load(std::memory_order_acquire)) return;
					const auto remaining = text.substr(measured);
					const auto count = remaining.size() <= BreakFinder::lengthEachSubdivision ? remaining.size() :
						SafeSegmentUtf8(remaining.substr(0, BreakFinder::lengthEachSubdivision));
					if (!count || !MeasureSegment(remaining.substr(0, count), geometry.positions.get() + measured)) {
						Fail();
						return;
					}
					for (size_t byte = 0; byte < count; ++byte)
						measuredWidth += geometry.positions[measured + byte];
					geometry.segments.emplace_back(static_cast<int>(measured), static_cast<int>(count));
					measured += count;
				}
				if (measured == text.size()) {
					// Preserve the original first-pass accumulation order. Only
					// scheduling boundaries change; the mean is fixed before any
					// residual replaces a measured advance.
					geometry.mean = measuredWidth / static_cast<XYPOSITION>(text.size());
					fullPhase = FullPhase::Convert;
				}
				return;
			}
			// Conversion is also chunked; otherwise an exceptionally long
			// numeric pass would still block new visible-line previews.
			const auto end = std::min(text.size(), converted + ChunkBytes / sizeof(float));
			for (; converted < end; ++converted) {
				const auto advance = geometry.positions[converted];
				geometry.positions[converted] = static_cast<float>(
					convertedPosition - geometry.mean * converted);
				convertedPosition += advance;
			}
			if (converted == text.size()) {
				geometry.positions[converted] = static_cast<float>(
					convertedPosition - geometry.mean * converted);
				geometry.width = geometry.positions[converted] + geometry.mean * converted;
				const auto above = std::ceil(geometry.width);
				if (above - geometry.width < 0.00001) geometry.width = above;
				state.store(State::Ready, std::memory_order_release);
			}
		}
		void Execute() override {
			if (cancelled.load(std::memory_order_acquire)) return;
			switch (state.load(std::memory_order_acquire)) {
			case State::Preparing: Prepare(); break;
			case State::Validating: Validate(); break;
			case State::Previewing: Preview(); break;
			case State::Paragraph: BuildParagraph(); break;
			case State::Measuring: Full(); break;
			default: break;
			}
		}
	};

	class Job final : public IBackgroundLineJob {
		Payload *payload;
	public:
		explicit Job(Payload *payload_) noexcept : payload(payload_) {}
		~Job() noexcept override {
			payload->cancelled.store(true, std::memory_order_release);
			Enqueue(payload, Priority::High, true);
		}
		BackgroundLineInput CopyBuffer() const noexcept override {
			if (payload->state.load(std::memory_order_acquire) != State::Copying) return {};
			return {payload->geometry.chars.get(),
				payload->request.hasStyles ? payload->geometry.styles.get() : nullptr};
		}
		void CommitSnapshot() override {
			auto expected = State::Copying;
			const auto next = payload->request.indexedPlain ? State::Previewing : State::Validating;
			if (!payload->state.compare_exchange_strong(expected, next,
				std::memory_order_acq_rel, std::memory_order_acquire))
				winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
			Enqueue(payload, Priority::High);
		}
		bool Ineligible() const noexcept override {
			return payload->state.load(std::memory_order_acquire) == State::Ineligible;
		}
		bool PreviewReady() const noexcept override {
			return payload->previewReady.load(std::memory_order_acquire);
		}
		bool PendingPreview() const noexcept override {
			if (payload->cancelled.load(std::memory_order_acquire)) return false;
			switch (payload->state.load(std::memory_order_acquire)) {
			case State::Preparing:
			case State::Copying:
			case State::Validating:
			case State::AwaitingParagraph:
			case State::Previewing:
				return true;
			case State::Measuring:
			case State::Ready:
				return payload->needsParagraph || payload->previewReady.load(std::memory_order_acquire);
			default:
				return false;
			}
		}
		void TryScheduleParagraph() noexcept override {
			// Only the UI calls this on its own job, after snapshot validation.
			if (payload->state.load(std::memory_order_acquire) != State::AwaitingParagraph) return;
			if (payload->ReserveParagraph()) {
				payload->state.store(State::Paragraph, std::memory_order_release);
				Enqueue(payload, Priority::High);
			}
		}
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		uint64_t FullStartedQpc() const noexcept override {
			return payload->fullStartedQpc.load(std::memory_order_acquire);
		}
#endif
		BackgroundLineGeometry TakePreview(Surface *paintSurface) override {
			if (!payload->previewReady.exchange(false, std::memory_order_acq_rel))
				winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
			if (paintSurface && payload->measuredLayouts) {
				if (auto *target = PaintPrefixes(paintSurface))
					payload->measuredLayouts->TransferTo(*target);
			}
			return std::move(payload->preview);
		}
		bool Failed() const noexcept override {
			return payload->state.load(std::memory_order_acquire) == State::Failed;
		}
		bool Ready() const noexcept override {
			return payload->state.load(std::memory_order_acquire) == State::Ready;
		}
		BackgroundLineGeometry Take() override {
			if (payload->state.load(std::memory_order_acquire) != State::Ready)
				winrt::throw_hresult(E_ILLEGAL_METHOD_CALL);
			auto result = std::move(payload->geometry);
			// Once the UI owns the result, the next paragraph need not wait
			// for this job's empty storage to retire on a worker.
			payload->ReleaseParagraphSlot();
			payload->state.store(State::Consumed, std::memory_order_release);
			return result;
		}
		void Retire(BackgroundLineGeometry geometry) noexcept override { RetireStorage(std::move(geometry)); }
	};

	Factory factory;
	FormatOf formatOf;
	Measure measure;
	std::shared_ptr<Cache> cache;
	static bool Charge(size_t bytes) noexcept {
		auto current = pendingBytes.load(std::memory_order_relaxed);
		for (;;) {
			// An unusually large single job can make progress; other requests
			// wait until its in-flight allocation charge is released.
			if (current && (current >= MaximumPendingBytes || bytes > MaximumPendingBytes - current))
				return false;
			if (bytes > (std::numeric_limits<size_t>::max)() - current) return false;
			if (pendingBytes.compare_exchange_weak(current, current + bytes,
				std::memory_order_acq_rel, std::memory_order_relaxed)) return true;
		}
	}
public:
	static unsigned ActiveWorkers() noexcept { return activeWorkers.load(std::memory_order_acquire); }
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	static void FailFull(unsigned count) noexcept { failedFullJobs.store(count, std::memory_order_release); }
	static void PauseWorkers(bool pause) noexcept {
		pausedWorkers.store(pause, std::memory_order_release);
		if (!pause) {
			auto &scheduler = Queue();
			std::lock_guard guard(scheduler.mutex);
			scheduler.Kick();
		}
	}
#endif
	DirectWriteLineLayoutService(IDWriteFactory *factory_, FormatOf formatOf_, Measure measure_) :
		factory(factory_), formatOf(formatOf_), measure(measure_) {}
	~DirectWriteLineLayoutService() noexcept override { ClearCache(); }
	void ClearCache() noexcept override { cache.reset(); }
	void Retire(BackgroundLineGeometry geometry) noexcept override { RetireStorage(std::move(geometry)); }
	std::unique_ptr<IBackgroundLineJob> Create(const Font *font, BackgroundLineRequest request,
		const FontMeasurements &measurements) override {
		constexpr auto previewBytes = PreviewSegmentLimit * BreakFinder::lengthEachSubdivision * (sizeof(float) + 2);
		if ((request.drawingOnly && request.prefixOnly.empty()) ||
			!request.length || request.length > static_cast<size_t>((std::numeric_limits<int>::max)()) ||
			request.capacity < request.length + 2 ||
			request.capacity > ((std::numeric_limits<size_t>::max)() - previewBytes) / (sizeof(float) + 2))
			winrt::throw_hresult(E_INVALIDARG);
		Queue().Initialize();
		const auto bytes = request.capacity * (sizeof(float) + 2) + previewBytes;
		if (!Charge(bytes)) return {};
		NOTEPADS_EDITOR_TRACE(submitTrace, WorkerSubmit);
		Payload *payload = nullptr;
		try {
			if (!cache) cache = std::shared_ptr<Cache>(new Cache, RetireCache);
			payload = new Payload;
			payload->charge = bytes;
			payload->factory = factory;
			payload->format = formatOf(font);
			payload->measure = measure;
			payload->measurements = measurements;
			payload->cache = cache;
			if (!request.prefixOnly.empty()) {
				if (!request.indexedPlain || request.hasStyles || request.prefixOnly.size() != request.length)
					winrt::throw_hresult(E_INVALIDARG);
				payload->state.store(State::Previewing, std::memory_order_relaxed);
			}
			payload->request = std::move(request);
			auto job = std::make_unique<Job>(payload);
			Enqueue(payload, payload->request.prefixOnly.empty() ? Priority::High : Priority::Paint);
			return job;
		} catch (...) {
			if (payload) {
				// No worker has accepted this payload and no full storage has
				// been allocated, so construction failure only releases metadata.
				delete payload;
			} else {
				pendingBytes.fetch_sub(bytes, std::memory_order_release);
			}
			throw;
		}
	}
};
}
