// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using Notepads.Features.Sessions;
using Notepads.Features.Sessions.Contracts;
using Notepads.Infrastructure.Runtime;
using Notepads.Presentation.Workspace;
using Windows.UI.Core;

namespace Notepads.Composition;

internal static class WindowContextFactory
{
    public static WindowContext Create(BootstrapContext bootstrap, SessionRegistry registry, CoreDispatcher dispatcher)
    {
        var scope = new SessionScopeData
        {
            OwnerId = bootstrap.IsPrimaryInstance ? SessionScopeData.GetStableOwner() : bootstrap.InstanceId,
            InstanceId = bootstrap.InstanceId,
            Kind = bootstrap.IsPrimaryInstance ? SessionScopeData.Primary : SessionScopeData.Secondary
        };
        var manifestFileName = SessionScopeData.GetManifestFileName(scope.OwnerId);
        var service = new SessionService(scope, manifestFileName, InstanceCatalog.GetLiveInstanceIds);
        return new WindowContext(BootstrapContext.ApplicationName, bootstrap.InstanceId, bootstrap.IsPrimaryInstance,
            scope.OwnerId, dispatcher, service, registry.Register, bootstrap.ReleaseInstanceOwnership,
            bootstrap.WindowMove, bootstrap.ProtocolScheme, bootstrap.CompleteWindowMove);
    }
}
