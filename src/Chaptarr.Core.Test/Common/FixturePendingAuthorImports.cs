using System;
using NzbDrone.Core.Books.Services;

namespace Chaptarr.Core.Test.Common
{
    internal static class FixturePendingAuthorImports
    {
        public static IPendingAuthorImportService Empty() =>
            InterfaceProxy.Proxy<IPendingAuthorImportService>((method, _) =>
                method.Name == nameof(IPendingAuthorImportService.ReconcileSetupCancellation)
                    ? null : throw new NotSupportedException(method.Name));
    }
}
