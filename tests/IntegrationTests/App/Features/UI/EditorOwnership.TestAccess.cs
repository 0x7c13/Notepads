// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditor
{
    internal Func<StorageFile, CancellationToken, Task> TestFileStatusMetadataRead;
    partial void BeforeFileStatusMetadataRead(StorageFile file, CancellationToken cancellation, ref Task observation) =>
        observation = TestFileStatusMetadataRead?.Invoke(file, cancellation);
    internal object TestFilePollingOwner => _fileStatusCheckerCancellationTokenSource;
    internal Task TestFilePollingCompletion => _fileStatusCheckerCompletion;
}
