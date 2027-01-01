// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Text;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Workspace;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditor
{
    internal bool HasPendingLineTransformation => TextEditorCore.HasCurrentLineTransformation;
    private TaskCompletionSource _lineTransformationFinished;
    internal Task PendingLineTransformation => HasPendingLineTransformation ? _lineTransformationFinished?.Task : null;

    internal async Task TransformSelectedLinesAsync(SelectedLineOperation operation)
    {
        using var request = new CancellationTokenSource();
        // A replacement may be queued before its native read lease starts.
        if (!CanExecuteSourceCommand || !CanChangeIndentation || ReplacementBusy() ||
            !TextEditorCore.TryBeginLineTransformation(request)) return;
        _lineTransformationFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await RunDocumentOperationAsync(async cancellation =>
            {
                if (!CanExecuteSourceCommand || !CanChangeIndentation || ReplacementBusy()) return;
                if (!await TextEditorCore.TransformSelectedLinesAsync(operation, cancellation) && CanExecuteSourceCommand)
                    NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("EditorTools_LineLimit"), 3000);
            }, request.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            LoggingService.LogError($"[{nameof(TextEditor)}] Line operation failed: {error.Message}");
            if (CanExecuteSourceCommand) NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("EditorTools_OperationFailed"), 3000);
        }
        finally
        {
            TextEditorCore.EndLineTransformation();
            _lineTransformationFinished.SetResult();
            _lineTransformationFinished = null;
        }
    }
}
