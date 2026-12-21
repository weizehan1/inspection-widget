using System;
using System.IO;
using InspectionWidget.Storage;

namespace InspectionWidget.Tests
{
    public static class InspectionFileTransferServiceTests
    {
        public static void RunAll()
        {
            TestRunner.Run("U盘同步：未配置、盘符失联与当日目录缺失分别返回对应状态", () =>
            {
                string temp = CreateTempDir();
                try
                {
                    string usbRoot = Path.Combine(temp, "usb");
                    string targetRoot = Path.Combine(temp, "outer");
                    Directory.CreateDirectory(targetRoot);
                    var svc = new InspectionFileTransferService();
                    DateTime day = new DateTime(2026, 11, 18);

                    UsbSyncResult r1 = svc.SyncFromUsb(null, targetRoot, "巡检-yyyy-MM-dd", day);
                    Assert.Equal(UsbSyncStatus.UsbRootNotConfigured, r1.Status);

                    UsbSyncResult r2 = svc.SyncFromUsb(usbRoot, targetRoot, "巡检-yyyy-MM-dd", day);
                    Assert.Equal(UsbSyncStatus.UsbRootNotFound, r2.Status);

                    Directory.CreateDirectory(usbRoot);
                    UsbSyncResult r3 = svc.SyncFromUsb(usbRoot, targetRoot, "巡检-yyyy-MM-dd", day);
                    Assert.Equal(UsbSyncStatus.UsbTodayFolderMissing, r3.Status);

                    UsbSyncResult r4 = svc.SyncFromUsb(usbRoot, null, "巡检-yyyy-MM-dd", day);
                    Assert.Equal(UsbSyncStatus.TargetRootNotConfigured, r4.Status);
                }
                finally
                {
                    CleanupDir(temp);
                }
            });

            TestRunner.Run("U盘同步：同内容跳过、同文件名不同内容自动顺延、不覆盖本地原文件", () =>
            {
                string temp = CreateTempDir();
                try
                {
                    string usbRoot = Path.Combine(temp, "usb");
                    string targetRoot = Path.Combine(temp, "outer");
                    string dateFolder = "巡检-2026-11-18";
                    string usbToday = Path.Combine(usbRoot, dateFolder);
                    string targetToday = Path.Combine(targetRoot, dateFolder);

                    Directory.CreateDirectory(Path.Combine(usbToday, "nested"));
                    File.WriteAllText(Path.Combine(usbToday, "inner-1.png"), "new-from-usb");
                    File.WriteAllText(Path.Combine(usbToday, "same.png"), "identical-bytes");
                    File.WriteAllText(Path.Combine(usbToday, "shared.png"), "usb-copy");
                    File.WriteAllText(Path.Combine(usbToday, "nested", "db.png"), "nested-img");

                    Directory.CreateDirectory(targetToday);
                    File.WriteAllText(Path.Combine(targetToday, "same.png"), "identical-bytes");
                    File.WriteAllText(Path.Combine(targetToday, "shared.png"), "outer-existing");

                    var svc = new InspectionFileTransferService();
                    DateTime day = new DateTime(2026, 11, 18);

                    UsbSyncResult first = svc.SyncFromUsb(usbRoot, targetRoot, "巡检-yyyy-MM-dd", day);
                    Assert.Equal(UsbSyncStatus.Success, first.Status);
                    Assert.Equal(3, first.CopiedFileCount);
                    Assert.Equal(1, first.SkippedFileCount);
                    Assert.Equal("outer-existing", File.ReadAllText(Path.Combine(targetToday, "shared.png")));
                    Assert.Equal("usb-copy", File.ReadAllText(Path.Combine(targetToday, "shared-1.png")));
                    Assert.Equal("new-from-usb", File.ReadAllText(Path.Combine(targetToday, "inner-1.png")));
                    Assert.Equal("nested-img", File.ReadAllText(Path.Combine(targetToday, "nested", "db.png")));

                    UsbSyncResult second = svc.SyncFromUsb(usbRoot, targetRoot, "巡检-yyyy-MM-dd", day);
                    Assert.Equal(UsbSyncStatus.Success, second.Status);
                    Assert.Equal(0, second.CopiedFileCount);
                    Assert.Equal(4, second.SkippedFileCount);
                }
                finally
                {
                    CleanupDir(temp);
                }
            });

            TestRunner.Run("U盘同步：目录重叠拒绝、空子目录惰性创建与点文件命名保持", () =>
            {
                string temp = CreateTempDir();
                try
                {
                    Assert.True(InspectionFileTransferService.PathsOverlap(
                        Path.Combine(temp, "inspections"),
                        Path.Combine(temp, "inspections", "usb")));
                    Assert.False(InspectionFileTransferService.PathsOverlap(
                        Path.Combine(temp, "inspections"),
                        Path.Combine(temp, "inspections2")));

                    string usbToday = Path.Combine(temp, "usb", "巡检-2026-11-18");
                    string targetRoot = Path.Combine(temp, "outer");
                    Directory.CreateDirectory(Path.Combine(usbToday, "empty-sub"));
                    File.WriteAllText(Path.Combine(usbToday, ".env"), "usb-env");

                    string targetToday = Path.Combine(targetRoot, "巡检-2026-11-18");
                    Directory.CreateDirectory(targetToday);
                    File.WriteAllText(Path.Combine(targetToday, ".env"), "local-env");

                    var svc = new InspectionFileTransferService();
                    DateTime day = new DateTime(2026, 11, 18);

                    UsbSyncResult syncRes = svc.SyncFromUsb(
                        Path.Combine(temp, "usb"), targetRoot, "巡检-yyyy-MM-dd", day);
                    Assert.Equal(UsbSyncStatus.Success, syncRes.Status);
                    Assert.Equal(1, syncRes.CopiedFileCount);
                    Assert.True(File.Exists(Path.Combine(targetToday, ".env-1")));
                    Assert.False(Directory.Exists(Path.Combine(targetToday, "empty-sub")),
                        "空子目录不应被预先创建");

                    UsbSyncResult overlapRes = svc.SyncFromUsb(
                        Path.Combine(temp, "outer", "nested"),
                        Path.Combine(temp, "outer"),
                        "巡检-yyyy-MM-dd",
                        day);
                    Assert.Equal(UsbSyncStatus.Error, overlapRes.Status);
                }
                finally
                {
                    CleanupDir(temp);
                }
            });

            TestRunner.Run("U盘同步：无残留临时文件且同名文件冲突多次按序顺延", () =>
            {
                string temp = CreateTempDir();
                try
                {
                    string usbToday = Path.Combine(temp, "usb", "巡检-2026-11-18");
                    string targetRoot = Path.Combine(temp, "outer");
                    string targetToday = Path.Combine(targetRoot, "巡检-2026-11-18");
                    Directory.CreateDirectory(usbToday);
                    Directory.CreateDirectory(targetToday);

                    File.WriteAllText(Path.Combine(targetToday, "shot.png"), "v0");
                    File.WriteAllText(Path.Combine(targetToday, "shot-1.png"), "v1");
                    File.WriteAllText(Path.Combine(usbToday, "shot.png"), "v2");

                    var svc = new InspectionFileTransferService();
                    UsbSyncResult res = svc.SyncFromUsb(
                        Path.Combine(temp, "usb"), targetRoot, "巡检-yyyy-MM-dd", new DateTime(2026, 11, 18));
                    Assert.Equal(UsbSyncStatus.Success, res.Status);
                    Assert.Equal(1, res.CopiedFileCount);
                    Assert.Equal("v2", File.ReadAllText(Path.Combine(targetToday, "shot-2.png")));
                    Assert.Equal(0, Directory.GetFiles(targetToday, "*.tmp").Length);
                }
                finally
                {
                    CleanupDir(temp);
                }
            });

            TestRunner.Run("U盘同步：源目录为空时返回成功且不创建目标目录", () =>
            {
                string temp = CreateTempDir();
                try
                {
                    string usbRoot = Path.Combine(temp, "usb");
                    string targetRoot = Path.Combine(temp, "outer");
                    Directory.CreateDirectory(Path.Combine(usbRoot, "巡检-2026-11-18"));
                    Directory.CreateDirectory(targetRoot);

                    var svc = new InspectionFileTransferService();
                    UsbSyncResult res = svc.SyncFromUsb(
                        usbRoot, targetRoot, "巡检-yyyy-MM-dd", new DateTime(2026, 11, 18));
                    Assert.Equal(UsbSyncStatus.Success, res.Status);
                    Assert.Equal(0, res.CopiedFileCount);
                    Assert.Equal(0, res.SkippedFileCount);
                    Assert.False(Directory.Exists(Path.Combine(targetRoot, "巡检-2026-11-18")));
                }
                finally
                {
                    CleanupDir(temp);
                }
            });

            TestRunner.Run("U盘同步：目标已存在同名文件阻挡同名子目录时自动顺延目录名", () =>
            {
                string temp = CreateTempDir();
                try
                {
                    string usbRoot = Path.Combine(temp, "usb");
                    string targetRoot = Path.Combine(temp, "outer");
                    string usbSub = Path.Combine(usbRoot, "巡检-2026-11-18", "group");
                    string targetToday = Path.Combine(targetRoot, "巡检-2026-11-18");
                    Directory.CreateDirectory(usbSub);
                    Directory.CreateDirectory(targetToday);
                    File.WriteAllText(Path.Combine(usbSub, "a.png"), "inside");
                    File.WriteAllText(Path.Combine(targetToday, "group"), "marker-file");

                    var svc = new InspectionFileTransferService();
                    UsbSyncResult res = svc.SyncFromUsb(
                        usbRoot, targetRoot, "巡检-yyyy-MM-dd", new DateTime(2026, 11, 18));
                    Assert.Equal(UsbSyncStatus.Success, res.Status);
                    Assert.Equal(1, res.CopiedFileCount);
                    Assert.Equal("inside", File.ReadAllText(Path.Combine(targetToday, "group-1", "a.png")));
                }
                finally
                {
                    CleanupDir(temp);
                }
            });

            TestRunner.Run("U盘同步：非法日期文件夹模式自动回退默认模式且支持空内容文件去重", () =>
            {
                string temp = CreateTempDir();
                try
                {
                    string usbRoot = Path.Combine(temp, "usb");
                    string targetRoot = Path.Combine(temp, "outer");
                    string usbToday = Path.Combine(usbRoot, "巡检-2026-11-18");
                    string targetToday = Path.Combine(targetRoot, "巡检-2026-11-18");
                    Directory.CreateDirectory(usbToday);
                    Directory.CreateDirectory(targetToday);
                    File.WriteAllBytes(Path.Combine(usbToday, "empty.png"), new byte[0]);
                    File.WriteAllBytes(Path.Combine(targetToday, "empty.png"), new byte[0]);

                    var svc = new InspectionFileTransferService();
                    UsbSyncResult res = svc.SyncFromUsb(
                        usbRoot, targetRoot, "../bad*", new DateTime(2026, 11, 18));
                    Assert.Equal(UsbSyncStatus.Success, res.Status);
                    Assert.Equal(0, res.CopiedFileCount);
                    Assert.Equal(1, res.SkippedFileCount);
                }
                finally
                {
                    CleanupDir(temp);
                }
            });
        }

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "iw_transfer_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void CleanupDir(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Directory.Delete(dir, true);
            }
            catch
            {
            }
        }
    }
}
