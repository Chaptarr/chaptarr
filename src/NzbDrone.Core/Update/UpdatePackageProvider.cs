using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NLog;
using NzbDrone.Common.Cloud;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Common.Http;
using NzbDrone.Core.Datastore;

namespace NzbDrone.Core.Update
{
    public interface IUpdatePackageProvider
    {
        UpdatePackage GetLatestUpdate(string branch, Version currentVersion);
        List<UpdatePackage> GetRecentUpdates(string branch, Version currentVersion, Version previousVersion = null);
    }

    public class UpdatePackageProvider : IUpdatePackageProvider
    {
        private static readonly Regex Sha256Regex = new Regex(@"^[a-fA-F0-9]{64}$", RegexOptions.Compiled);

        private readonly IHttpClient _httpClient;
        private readonly IHttpRequestBuilderFactory _requestBuilder;
        private readonly IPlatformInfo _platformInfo;
        private readonly IMainDatabase _mainDatabase;
        private readonly Logger _logger;

        public UpdatePackageProvider(IHttpClient httpClient, IChaptarrCloudRequestBuilder requestBuilder, IPlatformInfo platformInfo, IMainDatabase mainDatabase, Logger logger)
        {
            _platformInfo = platformInfo;
            _requestBuilder = requestBuilder.Services;
            _httpClient = httpClient;
            _mainDatabase = mainDatabase;
            _logger = logger;
        }

        public UpdatePackage GetLatestUpdate(string branch, Version currentVersion)
        {
            var request = _requestBuilder.Create()
                                         .Resource("/update/{branch}")
                                         .AddQueryParam("version", currentVersion)
                                         .AddQueryParam("os", OsInfo.Os.ToString().ToLowerInvariant())
                                         .AddQueryParam("arch", RuntimeInformation.OSArchitecture)
                                         .AddQueryParam("runtime", "netcore")
                                         .AddQueryParam("runtimeVer", _platformInfo.Version)
                                         .AddQueryParam("dbType", _mainDatabase.DatabaseType)
                                         .AddQueryParam("includeMajorVersion", true)
                                         .SetSegment("branch", branch);

            var update = _httpClient.Get<UpdatePackageAvailable>(request.Build()).Resource;

            if (!update.Available)
            {
                return null;
            }

            var available = update.UpdatePackage;

            // Safety: the update server should only return newer versions, but guard anyway so health checks
            // and the installer never treat the current version (or older) as an update.
            if (available?.Version == null || available.Version <= currentVersion)
            {
                return null;
            }

            if (!IsVerifiedUpdatePackage(available))
            {
                _logger.Warn("Services update package {0} is missing required verification metadata. Skipping update.", available.Version);
                return null;
            }

            return available;
        }

        private static bool IsVerifiedUpdatePackage(UpdatePackage package)
        {
            if (package == null)
            {
                return false;
            }

            if (package.FileName == null || package.FileName.Trim().Length == 0)
            {
                return false;
            }

            if (package.Url == null || package.Url.Trim().Length == 0)
            {
                return false;
            }

            if (package.Hash == null || package.Hash.Trim().Length == 0)
            {
                return false;
            }

            return Sha256Regex.IsMatch(package.Hash.Trim());
        }

        public List<UpdatePackage> GetRecentUpdates(string branch, Version currentVersion, Version previousVersion)
        {
            var request = _requestBuilder.Create()
                                         .Resource("/update/{branch}/changes")
                                         .AddQueryParam("version", currentVersion)
                                         .AddQueryParam("os", OsInfo.Os.ToString().ToLowerInvariant())
                                         .AddQueryParam("arch", RuntimeInformation.OSArchitecture)
                                         .AddQueryParam("runtime", "netcore")
                                         .AddQueryParam("runtimeVer", _platformInfo.Version)
                                         .SetSegment("branch", branch);

            if (previousVersion != null && previousVersion != currentVersion)
            {
                request.AddQueryParam("prevVersion", previousVersion);
            }

            var updates = _httpClient.Get<List<UpdatePackage>>(request.Build());

            // Supplement with Chaptarr enhancements
            return SupplementWithChaptarrEnhancements(updates.Resource, GetChaptarrEnhancements(currentVersion), currentVersion);
        }

        // internal static for direct testing (InternalsVisibleTo Chaptarr.Core.Test).
        internal static List<UpdatePackage> SupplementWithChaptarrEnhancements(List<UpdatePackage> originalUpdates, List<UpdatePackage> chaptarrEnhancements, Version currentVersion)
        {
            if (originalUpdates == null || originalUpdates.Count == 0)
            {
                return chaptarrEnhancements;
            }

            // Server rows are the canonical changelog history. The in-binary enhancements only
            // fill the gap for the running version: when the server doesn't know it yet (manifest
            // lagging a fresh release) or knows it without notes. Appending them onto whatever
            // row happens to be first would duplicate bullets or file them under the wrong version.
            var installedUpdate = originalUpdates.FirstOrDefault(u => IsSameRelease(u.Version, currentVersion));

            if (installedUpdate == null)
            {
                originalUpdates.Add(chaptarrEnhancements[0]);
            }
            else if (!HasChanges(installedUpdate.Changes))
            {
                installedUpdate.Changes = chaptarrEnhancements[0].Changes;
            }

            return originalUpdates;
        }

        private static bool HasChanges(UpdateChanges changes)
        {
            if (changes == null)
            {
                return false;
            }

            return (changes.New?.Count ?? 0) > 0 || (changes.Fixed?.Count ?? 0) > 0;
        }

        // BuildInfo.Version is always 4-part (AssemblyVersion 0.9.X.0) while manifest version
        // strings may be 3-part; System.Version treats the missing component as -1, so plain
        // equality calls 0.9.578 and 0.9.578.0 different releases. Compare with -1 read as 0.
        private static bool IsSameRelease(Version left, Version right)
        {
            if (left == null || right == null)
            {
                return false;
            }

            return left.Major == right.Major &&
                   left.Minor == right.Minor &&
                   Math.Max(left.Build, 0) == Math.Max(right.Build, 0) &&
                   Math.Max(left.Revision, 0) == Math.Max(right.Revision, 0);
        }

        private List<UpdatePackage> GetChaptarrEnhancements(Version currentVersion)
        {
            return new List<UpdatePackage>
            {
                new UpdatePackage
                {
                    Version = currentVersion,
                    ReleaseDate = DateTime.UtcNow,
                    Branch = "chaptarr",
                    Changes = new UpdateChanges
                    {
                        New = new List<string>
                        {
                            "Apps connected through Chaptarr's audiobook or ebook address, like Seerr, now see books you already have as complete (100%).",
                            "For anyone who has turned on Tag Audio Files with Metadata (Settings > Metadata, off by default): audio tags now include the series and its number, and with \"keep in sync\" they update when a book's series changes.",
                            "Also Embed/Replace Cover Art, for the same users: when Chaptarr writes a file's tags, it also puts in the matched edition's cover, replacing different embedded art (on by default).",
                            "Also for tag writing: tags aren't written when your files' length differs from the matched edition's by more than 5%, so the wrong book's details don't end up in your files (on by default). With Clean matched tags, M4B conversion keeps the source tags in that case.",
                            "Retag on the author list follows the Audiobooks or Ebooks tab, and the Retag preview explains which files will be skipped and why."
                        },
                        Fixed = new List<string>
                        {
                            "Worked to improve the speed of the book list, its A-Z bar, the author list and Wanted on large libraries. The first start after updating builds new database indexes, which can take a little while on very large libraries. Thanks @elric667 (PR #169).",
                            "On very large libraries, author and book pages load much faster when many books have no cover yet. Thanks @jordanfelle (PR #237).",
                            "MyAnonaMouse: Chaptarr picks up MAM's renewed login cookie during its account check (#257), searches send apostrophes as written (#379), unsatisfied-slot protection counts per MAM account, saving the indexer keeps your VIP status and member class, and System > Status says when MAM's account reply can't be read. Thanks @director-mouse (PR #308), @nmbrg and @brandon-billings.",
                            "Authors waiting on the metadata server are retried less often over time, up to every six hours, instead of every five minutes forever (#359), and cancelling an author's setup now sticks. Thanks @elric667 (PR #368).",
                            "Author and book photos are kept when a provider fails, a refresh no longer undoes your photo choice, covers follow automatic edition changes, damaged images are refused, and an image host that can't be found is paused instead of being tried for every cover.",
                            "If you use Calibre, a library that can't be reached is paused, waiting longer each time up to fifteen minutes, and an unusable reply from Calibre is no longer counted as saved.",
                            "Single sign-on (OIDC) no longer loops back to the login page when Chaptarr's email rules turn an account away (missing, unverified or not allowed); the login page now says why (#340). Thanks @benane and @jtruland (PR #283).",
                            "PostgreSQL: if your database's ID counters fell behind its records (for example after moving your data over from SQLite), Chaptarr now repairs them at startup instead of failing with duplicate-ID errors. Existing records keep their IDs. Thanks compgeek500.",
                            "Discord and Slack book-deleted and file-deleted notifications no longer show a stray $ in the title. Thanks Freeman.",
                            "Hardlinked imports stay shared with your download client. Chaptarr copies a file apart only when it rewrites its tags, which uses extra space for seeded files, and file dates and permissions apply to the shared file. Tags are never written through a symbolic link.",
                            "Audio tag writes change only what differs and keep your files' own track and disc numbers, also with Scrub. The album comes from the matched edition, and so does the title for single-file books; multi-part books keep their part titles."
                            }
                    }
                }
            };
        }
    }
}
