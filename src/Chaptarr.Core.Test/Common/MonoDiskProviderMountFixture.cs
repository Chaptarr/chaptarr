using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Mono.Disk;

namespace Chaptarr.Core.Test.Common
{
    [TestFixture]
    public class MonoDiskProviderMountFixture
    {
        private sealed class StubMount : IMount
        {
            public StubMount(string rootDirectory, string driveFormat, DriveType driveType)
            {
                RootDirectory = rootDirectory;
                DriveFormat = driveFormat;
                DriveType = driveType;
                Name = rootDirectory;
            }

            public long AvailableFreeSpace => 0;
            public string DriveFormat { get; }
            public DriveType DriveType { get; }
            public bool IsReady => true;
            public MountOptions MountOptions => null;
            public string Name { get; }
            public string RootDirectory { get; }
            public long TotalFreeSpace => 0;
            public long TotalSize => 0;
            public string VolumeLabel => null;
            public string VolumeName => Name;
        }

        private sealed class StubProcMountProvider : IProcMountProvider
        {
            private readonly List<IMount> _mounts;

            public StubProcMountProvider(params IMount[] mounts)
            {
                _mounts = mounts.ToList();
            }

            public List<IMount> GetMounts() => _mounts;
        }

        private sealed class TestableDiskProvider : DiskProvider
        {
            public TestableDiskProvider(IProcMountProvider procMountProvider)
                : base(procMountProvider, null, null, LogManager.GetCurrentClassLogger())
            {
            }

            public static List<IMount> Merge(IEnumerable<IMount> procMounts, IEnumerable<IMount> driveInfoMounts)
            {
                return MergeMounts(procMounts, driveInfoMounts);
            }
        }

        [Test]
        public void should_use_overmounted_filesystem_when_same_mount_point_is_listed_twice()
        {
            var lower = new StubMount("/mnt/media", "ext4", DriveType.Fixed);
            var upper = new StubMount("/mnt/media", "cifs", DriveType.Network);
            var diskProvider = new TestableDiskProvider(new StubProcMountProvider(lower, upper));

            var mounts = diskProvider.GetMounts().Where(m => m.RootDirectory == "/mnt/media").ToList();

            Assert.That(mounts, Has.Count.EqualTo(1));
            Assert.That(mounts[0], Is.SameAs(upper));
            Assert.That(mounts[0].DriveFormat, Is.EqualTo("cifs"));
            Assert.That(mounts[0].DriveType, Is.EqualTo(DriveType.Network));
        }

        [Test]
        public void should_keep_mount_order_and_prefer_proc_mounts_over_drive_info()
        {
            var root = new StubMount("/", "ext4", DriveType.Fixed);
            var lower = new StubMount("/mnt/media", "ext4", DriveType.Fixed);
            var data = new StubMount("/data", "xfs", DriveType.Fixed);
            var upper = new StubMount("/mnt/media", "cifs", DriveType.Network);
            var driveInfoMedia = new StubMount("/mnt/media", "ext4", DriveType.Fixed);
            var driveInfoOnly = new StubMount("/mnt/usb", "vfat", DriveType.Removable);

            var mounts = TestableDiskProvider.Merge(
                new IMount[] { root, lower, data, upper },
                new IMount[] { driveInfoMedia, driveInfoOnly });

            Assert.That(mounts, Is.EqualTo(new IMount[] { root, upper, data, driveInfoOnly }));
        }
    }
}
