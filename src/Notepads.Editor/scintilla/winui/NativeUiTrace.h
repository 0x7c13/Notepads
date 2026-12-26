// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#pragma once

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
#include <windows.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <limits>
#include <utility>

namespace Notepads::Editor::Diagnostics::UiTrace
{
    inline constexpr uint32_t AbiVersion = 2;
    inline constexpr uint32_t Capacity = 8192;
    inline constexpr uint32_t WordsPerRecord = 10;
    inline constexpr uint32_t MaximumWords = Capacity * WordsPerRecord;
    enum class Phase : uint64_t {
        IdleTick = 1, UpdatesNeeded = 2, LayoutLineRebuild = 3,
        LeadingLayoutPreview = 4, LeadingLayoutsReady = 5,
        IdleWork = 6, EditorIdle = 7, MeasurementSurface = 8,
        LeadingMeasure = 9, CalculatePositions = 10, WidthPublish = 11,
        PaintIndex = 12, LayoutRelease = 13, TextPaint = 14,
        WorkerPublish = 15, WorkerSubmit = 16, ScrollbarUpdate = 17, BackgroundAdopt = 18,
        WorkerMeasure = 19, WorkerRetire = 20, ForegroundLayoutCompletion = 21,
        LayoutStorageAllocate = 22, LeadingEligibility = 23, StyleSnapshotCopy = 24,
        TextSnapshotCopy = 25, LeadingCharacterScan = 26, ParagraphEligibility = 27,
        PositionStorageClear = 28, LayoutRevalidate = 29, ScreenLineLayoutCreate = 30,
        TsfLayoutRequested = 31, AutomationRangeRectangles = 32,
        SnapshotChunkCopy = 33, WorkerValidatePreview = 34,
        WorkerParagraph = 35, ForegroundParagraph = 36, ParagraphPaint = 37, ParagraphWhitespaceBackground = 38,
        SearchSlice = 39, SearchSubmit = 40, SearchWorker = 41, SearchResume = 42,
        SearchPublish = 43, SearchReturn = 44, SearchComplete = 45, InlineChanges = 46, InputNotify = 47,
        SurfaceBegin = 48, SurfacePaint = 49, SurfaceFinish = 50,
        InlinePaintDeferred = 51, InlineRedraw = 52, InlineFinalize = 53, WindowBounds = 54,
        SetSelectionRange = 55, EnsureVisible = 56, SelectionNotify = 57, InlineTimers = 58,
        InlineIdle = 59, InlineHistory = 60, InlineRestore = 61,
        ReuseMeasurement = 62, TakePaintPreview = 63
    };

    // One completed interval per record, in completion order:
    // phase, id, parent, thread, begin/end QPC, begin/end CPU 100ns,
    // begin/end thread cycles. CPU counters may have coarse granularity.
    using Record = std::array<uint64_t, WordsPerRecord>;
    inline std::array<Record, Capacity> records{};
    inline SRWLOCK mutex = SRWLOCK_INIT;
    inline std::atomic<uint64_t> activeGeneration{};
    inline std::atomic<DWORD> ownerThread{};
    // The remaining shared fields are accessed only under mutex.
    inline uint64_t generationCounter{}, nextScope{}, dropped{}, inFlight{};
    inline uint32_t count{};
    inline thread_local uint64_t threadGeneration{}, currentScope{};

    class Lock final
    {
      public:
        Lock() noexcept { ::AcquireSRWLockExclusive(&mutex); }
        ~Lock() noexcept { ::ReleaseSRWLockExclusive(&mutex); }
        Lock(Lock const &) = delete;
        Lock &operator=(Lock const &) = delete;
    };
    inline uint64_t Sum(uint64_t left, uint64_t right) noexcept
    {
        constexpr auto maximum = (std::numeric_limits<uint64_t>::max)();
        return right > maximum - left ? maximum : left + right;
    }
    inline void Drop() noexcept { dropped = Sum(dropped, 1); }
    inline bool Tick(uint64_t &value) noexcept
    {
        LARGE_INTEGER time{};
        if (!::QueryPerformanceCounter(&time) || time.QuadPart < 0) return false;
        value = static_cast<uint64_t>(time.QuadPart);
        return true;
    }
    inline uint64_t ThreadCpu() noexcept
    {
        FILETIME created{}, exited{}, kernel{}, user{};
        if (!::GetThreadTimes(::GetCurrentThread(), &created, &exited, &kernel, &user)) return 0;
        const auto value = [](FILETIME time) {
            return (static_cast<uint64_t>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
        };
        return value(kernel) + value(user);
    }
    inline uint64_t ThreadCycles() noexcept
    {
#if WINAPI_FAMILY_PARTITION(WINAPI_PARTITION_DESKTOP | WINAPI_PARTITION_SYSTEM)
        ULONG64 cycles{};
        ::QueryThreadCycleTime(::GetCurrentThread(), &cycles);
        return cycles;
#else
        return 0;
#endif
    }

    // The caller binds an inactive trace to its current UI thread. The editor
    // does not query CoreWindow or retain a control merely to prove UI affinity.
    inline uint32_t Start(uint32_t abi, uint64_t *generation, uint64_t *frequency) noexcept
    {
        if (!generation || !frequency) return ERROR_INVALID_PARAMETER;
        *generation = *frequency = 0;
        if (abi != AbiVersion) return ERROR_REVISION_MISMATCH;
        const auto caller = ::GetCurrentThreadId();
        Lock guard;
        if (activeGeneration.load(std::memory_order_relaxed))
            return ownerThread.load(std::memory_order_relaxed) == caller ? ERROR_BUSY : ERROR_ACCESS_DENIED;
        if (generationCounter == (std::numeric_limits<uint64_t>::max)()) return ERROR_ARITHMETIC_OVERFLOW;
        LARGE_INTEGER rate{};
        if (!::QueryPerformanceFrequency(&rate) || rate.QuadPart <= 0) return ERROR_GEN_FAILURE;
        const auto next = ++generationCounter;
        count = 0;
        dropped = inFlight = nextScope = 0;
        threadGeneration = next;
        currentScope = 0;
        ownerThread.store(caller, std::memory_order_release);
        activeGeneration.store(next, std::memory_order_release);
        *generation = next;
        *frequency = static_cast<uint64_t>(rate.QuadPart);
        return ERROR_SUCCESS;
    }

    // An insufficient buffer/query does not end or reset the active trace.
    // Successful Stop counts unfinished UI scopes as dropped, then disables
    // the generation. Workers report completion-only intervals: unfinished
    // worker intervals at Stop are omitted, not counted as dropped. No late
    // destructor can append to a subsequent generation. A drain consumes
    // completed records and keeps UI scopes in flight alive.
    inline uint32_t Read(uint32_t abi, uint64_t generation, uint64_t *words, uint32_t capacityWords,
                         uint32_t *writtenWords, uint64_t *droppedScopes, bool stop) noexcept
    {
        if (!writtenWords || !droppedScopes || (!words && capacityWords)) return ERROR_INVALID_PARAMETER;
        *writtenWords = 0;
        *droppedScopes = 0;
        if (abi != AbiVersion) return ERROR_REVISION_MISMATCH;
        const auto caller = ::GetCurrentThreadId();
        Lock guard;
        if (ownerThread.load(std::memory_order_relaxed) && ownerThread.load(std::memory_order_relaxed) != caller)
            return ERROR_ACCESS_DENIED;
        if (!generation || activeGeneration.load(std::memory_order_relaxed) != generation) return ERROR_INVALID_STATE;
        const auto required = count * WordsPerRecord;
        *writtenWords = required;
        *droppedScopes = stop ? Sum(dropped, inFlight) : dropped;
        if (!words || capacityWords < required) return ERROR_INSUFFICIENT_BUFFER;
        if (stop)
        {
            activeGeneration.store(0, std::memory_order_release);
            threadGeneration = currentScope = 0;
            inFlight = 0;
        }
        for (uint32_t index = 0; index < count; ++index)
            for (uint32_t word = 0; word < WordsPerRecord; ++word)
                words[index * WordsPerRecord + word] = records[index][word];
        count = 0;
        dropped = 0;
        return ERROR_SUCCESS;
    }

    class Scope final
    {
        uint64_t _generation{}, _id{}, _parent{}, _begin{}, _cpu{}, _cycles{};
        DWORD _thread{};
        Phase _phase;
      public:
        explicit Scope(Phase phase) noexcept : _phase(phase)
        {
            const auto generation = activeGeneration.load(std::memory_order_acquire);
            if (!generation) return;
            const auto caller = ::GetCurrentThreadId();
            if (ownerThread.load(std::memory_order_acquire) != caller) return;
            Lock guard;
            if (activeGeneration.load(std::memory_order_relaxed) != generation ||
                ownerThread.load(std::memory_order_relaxed) != caller) return;
            if (nextScope == (std::numeric_limits<uint64_t>::max)() || !Tick(_begin)) { Drop(); return; }
            _generation = generation;
            _cpu = ThreadCpu();
            _cycles = ThreadCycles();
            _thread = caller;
            _id = ++nextScope;
            if (threadGeneration != generation) { threadGeneration = generation; currentScope = 0; }
            _parent = std::exchange(currentScope, _id);
            ++inFlight;
        }
        ~Scope() noexcept
        {
            if (!_generation) return;
            uint64_t end{};
            const bool clock = Tick(end);
            const auto cpu = ThreadCpu();
            const auto cycles = ThreadCycles();
            const bool stack = threadGeneration == _generation && currentScope == _id;
            if (stack) currentScope = _parent;
            Lock guard;
            if (activeGeneration.load(std::memory_order_relaxed) != _generation) return;
            if (inFlight) --inFlight;
            else { Drop(); return; }
            if (::GetCurrentThreadId() != _thread || !stack || !clock || end < _begin || count >= Capacity)
            {
                Drop();
                return;
            }
            records[count++] = {static_cast<uint64_t>(_phase), _id, _parent, _thread, _begin, end,
                _cpu, (std::max)(_cpu, cpu), _cycles, (std::max)(_cycles, cycles)};
        }
        Scope(Scope const &) = delete;
        Scope &operator=(Scope const &) = delete;
    };

    // Workers capture the active generation on submission. Completed intervals
    // can join that generation, while late completions cannot join a new one.
    class BackgroundScope final {
        uint64_t generation, begin{}, cpu{}, cycles{};
        Phase phase;
    public:
        BackgroundScope(uint64_t generation_, Phase phase_) noexcept :
            generation(generation_), phase(phase_) {
            if (!generation || !Tick(begin)) { generation = 0; return; }
            cpu = ThreadCpu();
            cycles = ThreadCycles();
        }
        ~BackgroundScope() noexcept {
            if (!generation) return;
            uint64_t end{};
            if (!Tick(end) || end < begin) return;
            const auto cpuEnd = (std::max)(cpu, ThreadCpu());
            const auto cyclesEnd = (std::max)(cycles, ThreadCycles());
            Lock guard;
            if (activeGeneration.load(std::memory_order_relaxed) != generation) return;
            if (count >= Capacity || nextScope == (std::numeric_limits<uint64_t>::max)()) { Drop(); return; }
            records[count++] = {static_cast<uint64_t>(phase), ++nextScope, 0, ::GetCurrentThreadId(),
                begin, end, cpu, cpuEnd, cycles, cyclesEnd};
        }
    };
}
#define NOTEPADS_EDITOR_TRACE(name, phase) \
    ::Notepads::Editor::Diagnostics::UiTrace::Scope name{::Notepads::Editor::Diagnostics::UiTrace::Phase::phase}
#else
#define NOTEPADS_EDITOR_TRACE(name, phase) ((void)0)
#endif
