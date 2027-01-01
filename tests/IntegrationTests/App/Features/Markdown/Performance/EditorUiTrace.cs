// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace NotepadsIntegrationTests;

// This bridge is compiled only into the isolated App test host. Its referenced
// editor variant exports bounded numeric diagnostics; product DLLs do not.
// Dropped includes unfinished UI scopes and record overflow, while worker
// intervals still running when Stop is called are omitted from the trace.
internal sealed partial class EditorUiTrace
{
    private const uint AbiVersion = 2;
    internal const int RecordWords = 10;
    private const int CapacityWords = 8192 * RecordWords;
    private static readonly ulong[] Buffer = new ulong[CapacityWords];
    private readonly ulong _generation;
    private bool _stopped;

    private EditorUiTrace(ulong generation) => _generation = generation;

    internal static void Prepare() => GC.KeepAlive(Buffer);

    internal static EditorUiTrace Start()
    {
        Check(StartNative(AbiVersion, out var generation, out var frequency));
        if (generation == 0 || frequency != checked((ulong)Stopwatch.Frequency))
        {
            unsafe { fixed (ulong* words = Buffer) StopNative(AbiVersion, generation, words, CapacityWords, out _, out _); }
            throw new InvalidOperationException("Editor trace clock or generation mismatch.");
        }
        return new EditorUiTrace(generation);
    }

    internal Result Stop() => Read(stop: true);

    internal Result Drain() => Read(stop: false);

    private unsafe Result Read(bool stop)
    {
        if (_stopped) throw new InvalidOperationException("The editor trace was already stopped.");
        uint written;
        ulong dropped;
        fixed (ulong* words = Buffer)
        {
            var error = stop
                ? StopNative(AbiVersion, _generation, words, CapacityWords, out written, out dropped)
                : DrainNative(AbiVersion, _generation, words, CapacityWords, out written, out dropped);
            Check(error);
        }
        _stopped = stop;
        if (written > CapacityWords || written % RecordWords != 0)
            throw new InvalidOperationException("The editor trace returned an invalid record length.");
        return new Result(_generation, dropped, Buffer.AsSpan(0, checked((int)written)).ToArray());
    }

    private static void Check(uint error)
    {
        if (error != 0) throw new Win32Exception(checked((int)error), "The isolated editor UI trace failed.");
    }

    internal sealed record Result(ulong Generation, ulong Dropped, ulong[] Words)
    {
        internal void Write(Utf8JsonWriter json)
        {
            json.WriteStartObject("editorTrace");
            json.WriteNumber("abi", AbiVersion); json.WriteNumber("generation", Generation);
            json.WriteNumber("droppedScopes", Dropped);
            json.WriteString("scope", "Completed editor UI and snapshot-worker scopes on the same QPC clock, with OS-granularity thread CPU counters.");
            json.WriteStartArray("records");
            for (var index = 0; index < Words.Length; index += RecordWords)
            {
                var name = Words[index] switch
                {
                    1 => "editor-idle",
                    2 => "editor-updates",
                    3 => "editor-layout-rebuild",
                    4 => "editor-leading-layout-preview",
                    5 => "editor-leading-layouts-ready",
                    6 => "editor-idle-work",
                    7 => "editor-core-idle",
                    8 => "editor-measurement-surface",
                    9 => "editor-leading-measure",
                    10 => "editor-calculate-positions",
                    11 => "editor-width-publish",
                    12 => "editor-paint-index",
                    13 => "editor-layout-release",
                    14 => "editor-text-paint",
                    15 => "editor-worker-publish",
                    16 => "editor-worker-submit",
                    17 => "editor-scrollbar-update",
                    18 => "editor-background-adopt",
                    19 => "editor-worker-measure",
                    20 => "editor-worker-retire",
                    21 => "editor-foreground-layout-completion",
                    22 => "editor-layout-storage-allocate",
                    23 => "editor-leading-eligibility",
                    24 => "editor-style-snapshot-copy",
                    25 => "editor-text-snapshot-copy",
                    26 => "editor-leading-character-scan",
                    27 => "editor-paragraph-eligibility",
                    28 => "editor-position-storage-clear",
                    29 => "editor-layout-revalidate",
                    30 => "editor-screen-line-layout-create",
                    31 => "editor-tsf-layout-requested",
                    32 => "editor-automation-range-rectangles",
                    33 => "editor-snapshot-chunk-copy",
                    34 => "editor-worker-validate-preview",
                    35 => "editor-worker-paragraph",
                    36 => "editor-foreground-paragraph",
                    37 => "editor-paragraph-paint",
                    38 => "editor-paragraph-whitespace-background",
                    39 => "editor-search-slice",
                    40 => "editor-search-submit",
                    41 => "editor-search-worker",
                    42 => "editor-search-resume",
                    43 => "editor-search-publish",
                    44 => "editor-search-return",
                    45 => "editor-search-complete",
                    46 => "editor-inline-changes",
                    47 => "editor-input-notify",
                    48 => "editor-surface-begin",
                    49 => "editor-surface-paint",
                    50 => "editor-surface-finish",
                    51 => "editor-inline-paint-deferred",
                    52 => "editor-inline-redraw",
                    53 => "editor-inline-finalize",
                    54 => "editor-window-bounds",
                    55 => "editor-set-selection-range",
                    56 => "editor-ensure-visible",
                    57 => "editor-selection-notify",
                    58 => "editor-inline-timers",
                    59 => "editor-inline-idle",
                    60 => "editor-inline-history",
                    61 => "editor-inline-restore",
                    62 => "editor-reuse-measurement",
                    63 => "editor-take-paint-preview",
                    _ => throw new InvalidOperationException("Unknown editor trace phase.")
                };
                json.WriteStartObject(); json.WriteString("phase", name);
                json.WriteNumber("id", Words[index + 1]); json.WriteNumber("parent", Words[index + 2]);
                json.WriteNumber("threadId", Words[index + 3]); json.WriteNumber("startQpc", Words[index + 4]);
                json.WriteNumber("endQpc", Words[index + 5]);
                json.WriteNumber("startCpu100ns", Words[index + 6]);
                json.WriteNumber("endCpu100ns", Words[index + 7]);
                json.WriteNumber("startThreadCycles", Words[index + 8]);
                json.WriteNumber("endThreadCycles", Words[index + 9]); json.WriteEndObject();
            }
            json.WriteEndArray(); json.WriteEndObject();
        }
    }

    [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorUiTraceStart")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial uint StartNative(uint abiVersion, out ulong generation, out ulong frequency);

    [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorUiTraceStop")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe partial uint StopNative(uint abiVersion, ulong generation, ulong* words, uint capacityWords,
        out uint writtenWords, out ulong droppedScopes);

    [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorUiTraceDrain")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe partial uint DrainNative(uint abiVersion, ulong generation, ulong* words, uint capacityWords,
        out uint writtenWords, out ulong droppedScopes);
}
