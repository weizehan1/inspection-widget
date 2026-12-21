using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace InspectionWidget.Config
{
    /// <summary>设备表格的一行；空名称是允许的草稿态，提交时才校验必填。支持 INotifyPropertyChanged 自动联动脏状态。</summary>
    public sealed class DeviceDraftItem : INotifyPropertyChanged
    {
        private string _name;

        public event PropertyChangedEventHandler PropertyChanged;

        public DeviceDraftItem()
        {
        }

        public DeviceDraftItem(string name)
        {
            _name = name;
        }

        public string Name
        {
            get { return _name; }
            set
            {
                if (string.Equals(_name, value, StringComparison.Ordinal))
                    return;
                _name = value;
                PropertyChangedEventHandler handler = PropertyChanged;
                if (handler != null)
                    handler(this, new PropertyChangedEventArgs("Name"));
            }
        }
    }

    /// <summary>凭据草稿行：只保存密文基线与编辑状态，不保存明文引用。</summary>
    public sealed class CredentialDraft
    {
        public string Id;
        public string Title;
        public string OriginalSecret;
        public string Hotkey;
        public bool IsNew;
        public bool Cleared;
        public bool OriginalNeedsReset;

        public CredentialDraft Clone()
        {
            return new CredentialDraft
            {
                Id = Id,
                Title = Title,
                OriginalSecret = OriginalSecret,
                Hotkey = Hotkey,
                IsNew = IsNew,
                Cleared = Cleared,
                OriginalNeedsReset = OriginalNeedsReset
            };
        }
    }

    /// <summary>待提交的设备改名记录；用于应用设置后把已点过状态迁移到新设备名。</summary>
    public sealed class DeviceRenameRecord
    {
        public string OldName;
        public string NewName;
    }

    /// <summary>
    /// 设置窗口唯一编辑态：DataGridView、凭据行和导入候选都引用这里，
    /// 不再维护第二份可漂移的字符串列表。
    /// </summary>
    public sealed class SettingsDraft
    {
        public readonly BindingList<DeviceDraftItem> Devices = new BindingList<DeviceDraftItem>();
        public readonly List<CredentialDraft> Credentials = new List<CredentialDraft>();
        /// <summary>快捷链接草稿（v1.1.0）：与配置原列表不共享引用。</summary>
        public readonly BindingList<QuickLinkEntry> QuickLinks = new BindingList<QuickLinkEntry>();
        /// <summary>设备级关联引用草稿（v2.0.0）：与配置原列表不共享引用。</summary>
        public readonly List<DeviceBindingEntry> DeviceBindings = new List<DeviceBindingEntry>();
        public readonly List<DeviceRenameRecord> PendingDeviceRenames = new List<DeviceRenameRecord>();
        public bool PendingImportDeviceReplace;

        public string RootPath;
        public string UsbSyncRootPath;
        public string FolderPattern;
        public bool AutoClearClipboard;
        public int UiScalePercent;
        public CaptureMode CaptureMode;
        public bool IsDeviceCollapsed;
        public bool IsCredentialCollapsed;
        public bool PlanModeEnabled;
        public bool HideVisitedDevices = true;
        public bool ReduceMotion;
        public bool PrivacyMode;
        public string LastDevice;
        public int? WindowLeft;
        public int? WindowTop;
        public bool TrayHintShown;

        public string SavedRevision;
        public bool ImportPending;

        public static SettingsDraft FromConfig(AppConfig config, string revision)
        {
            if (config == null) config = AppConfig.CreateDefault();
            var draft = new SettingsDraft();
            draft.LoadFrom(config);
            draft.SavedRevision = revision;
            return draft;
        }

        public void LoadFrom(AppConfig config)
        {
            if (config == null) config = AppConfig.CreateDefault();
            config.EnsureStableIds();
            Devices.RaiseListChangedEvents = false;
            try
            {
                Devices.Clear();
                if (config.Devices != null)
                {
                    for (int i = 0; i < config.Devices.Count; i++)
                        Devices.Add(new DeviceDraftItem(config.Devices[i] ?? string.Empty));
                }
            }
            finally
            {
                Devices.RaiseListChangedEvents = true;
                Devices.ResetBindings();
            }

            Credentials.Clear();
            if (config.Credentials != null)
            {
                for (int i = 0; i < config.Credentials.Count; i++)
                {
                    CredentialEntry entry = config.Credentials[i];
                    if (entry == null) continue;
                    Credentials.Add(new CredentialDraft
                    {
                        Id = entry.Id,
                        Title = entry.Title,
                        OriginalSecret = entry.EncryptedSecret,
                        Hotkey = entry.Hotkey,
                        IsNew = false,
                        Cleared = false,
                        OriginalNeedsReset = entry.NeedsReset
                            || string.IsNullOrEmpty(entry.EncryptedSecret)
                    });
                }
            }

            RootPath = config.RootPath;
            UsbSyncRootPath = config.UsbSyncRootPath;
            FolderPattern = FolderNamePattern.Normalize(config.FolderNamePattern);
            AutoClearClipboard = config.AutoClearClipboard;
            UiScalePercent = UiScale.Normalize(config.UiScalePercent);
            CaptureMode = config.CaptureMode;
            IsDeviceCollapsed = config.IsDeviceCollapsed;
            IsCredentialCollapsed = config.IsCredentialCollapsed;
            LastDevice = config.LastDevice;
            WindowLeft = config.WindowLeft;
            WindowTop = config.WindowTop;
            TrayHintShown = config.TrayHintShown;
            QuickLinkCloner.ReplaceInto(QuickLinks, config.QuickLinks);
            DeviceBindings.Clear();
            if (config.DeviceBindings != null)
            {
                for (int i = 0; i < config.DeviceBindings.Count; i++)
                {
                    if (config.DeviceBindings[i] != null)
                        DeviceBindings.Add(config.DeviceBindings[i].Clone());
                }
            }
            PlanModeEnabled = config.PlanModeEnabled;
            HideVisitedDevices = config.HideVisitedDevices;
            ReduceMotion = config.ReduceMotion;
            PrivacyMode = config.PrivacyMode;
            PendingDeviceRenames.Clear();
            PendingImportDeviceReplace = false;
        }

        public List<string> DeviceNames()
        {
            var result = new List<string>();
            for (int i = 0; i < Devices.Count; i++)
                result.Add(Devices[i] == null ? null : Devices[i].Name);
            return result;
        }

        public int AddBlankDevice()
        {
            var item = new DeviceDraftItem(string.Empty);
            Devices.Add(item);
            return Devices.Count - 1;
        }

        public bool RemoveDeviceAt(int index)
        {
            if (index < 0 || index >= Devices.Count)
                return false;
            string removed = Devices[index] == null ? null : Devices[index].Name;
            Devices.RemoveAt(index);
            if (removed != null && string.Equals(LastDevice, removed, StringComparison.OrdinalIgnoreCase))
                LastDevice = null;
            if (!string.IsNullOrWhiteSpace(removed))
            {
                DeviceBindings.RemoveAll(delegate(DeviceBindingEntry b)
                {
                    return b != null && string.Equals(b.DeviceName, removed.Trim(), StringComparison.OrdinalIgnoreCase);
                });
            }
            return true;
        }

        public bool MoveDevice(int index, int delta)
        {
            return ListReorder.Move(Devices, index, delta);
        }

        /// <summary>旧名称的 LastDevice 跟随新名称；大小写改名也按不区分大小写跟随。</summary>
        public void ApplyDeviceRename(string oldName, string newName)
        {
            if (oldName == null || newName == null)
                return;
            if (string.Equals(LastDevice, oldName, StringComparison.OrdinalIgnoreCase))
                LastDevice = newName;
            string oldTrimmed = oldName.Trim();
            string newTrimmed = newName.Trim();
            if (!string.IsNullOrEmpty(oldTrimmed) && !string.IsNullOrEmpty(newTrimmed)
                && !string.Equals(oldTrimmed, newTrimmed, StringComparison.Ordinal))
            {
                PendingDeviceRenames.Add(new DeviceRenameRecord
                {
                    OldName = oldTrimmed,
                    NewName = newTrimmed
                });
                for (int i = 0; i < DeviceBindings.Count; i++)
                {
                    DeviceBindingEntry b = DeviceBindings[i];
                    if (b != null && string.Equals(b.DeviceName, oldTrimmed, StringComparison.OrdinalIgnoreCase))
                        b.DeviceName = newTrimmed;
                }
            }
        }

        public bool ContainsDevice(string name)
        {
            if (name == null) return false;
            for (int i = 0; i < Devices.Count; i++)
            {
                string current = Devices[i] == null ? null : Devices[i].Name;
                if (string.Equals(current, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public void ReplaceDevices(IList<string> names)
        {
            Devices.RaiseListChangedEvents = false;
            try
            {
                Devices.Clear();
                if (names != null)
                {
                    for (int i = 0; i < names.Count; i++)
                        Devices.Add(new DeviceDraftItem(names[i]));
                }
            }
            finally
            {
                Devices.RaiseListChangedEvents = true;
                Devices.ResetBindings();
            }
        }

        public void MergeDevices(IList<string> incoming)
        {
            List<string> merged = ConfigTransfer.MergeDeviceNames(DeviceNames(), incoming);
            ReplaceDevices(merged);
        }

        public void ApplyPlan(ConfigImportPlan plan, bool mergeOnly)
        {
            if (plan == null) return;
            ReplaceDevices(plan.Devices);
            LastDevice = plan.Result.LastDevice;
            if (!mergeOnly)
            {
                RootPath = plan.Result.RootPath;
                UsbSyncRootPath = plan.Result.UsbSyncRootPath;
                FolderPattern = FolderNamePattern.Normalize(plan.Result.FolderNamePattern);
                AutoClearClipboard = plan.Result.AutoClearClipboard;
                UiScalePercent = UiScale.Normalize(plan.Result.UiScalePercent);
                CaptureMode = plan.Result.CaptureMode;
                IsDeviceCollapsed = plan.Result.IsDeviceCollapsed;
                IsCredentialCollapsed = plan.Result.IsCredentialCollapsed;
                WindowLeft = plan.Result.WindowLeft;
                WindowTop = plan.Result.WindowTop;
                TrayHintShown = plan.Result.TrayHintShown;
                // 源存在新字段才替换；缺字段时 plan.Result 已保留本机值，
                // 这里只做深拷贝，不抹除草稿中已有的链接与开关。
                QuickLinkCloner.ReplaceInto(QuickLinks, plan.Result.QuickLinks);
                DeviceBindings.Clear();
                if (plan.Result.DeviceBindings != null)
                {
                    for (int i = 0; i < plan.Result.DeviceBindings.Count; i++)
                    {
                        if (plan.Result.DeviceBindings[i] != null)
                            DeviceBindings.Add(plan.Result.DeviceBindings[i].Clone());
                    }
                }
                PlanModeEnabled = plan.Result.PlanModeEnabled;
                HideVisitedDevices = plan.Result.HideVisitedDevices;
                ReduceMotion = plan.Result.ReduceMotion;
                PrivacyMode = plan.Result.PrivacyMode;
                if (plan.DevicesReplaced)
                {
                    PendingImportDeviceReplace = true;
                    PendingDeviceRenames.Clear();
                }
            }

            if (plan.CredentialsReplaced)
            {
                Credentials.Clear();
                if (plan.Credentials != null)
                {
                    for (int i = 0; i < plan.Credentials.Count; i++)
                    {
                        CredentialEntry entry = plan.Credentials[i];
                        Credentials.Add(new CredentialDraft
                        {
                            Id = entry.Id,
                            Title = entry.Title,
                            OriginalSecret = entry.EncryptedSecret,
                            Hotkey = entry.Hotkey,
                            IsNew = false,
                            Cleared = false,
                            OriginalNeedsReset = entry.NeedsReset
                                || string.IsNullOrEmpty(entry.EncryptedSecret)
                        });
                    }
                }
            }

            ImportPending = true;
        }

        /// <summary>应用成功后把整个草稿的已保存基线对齐到落盘结果。</summary>
        public void AcceptSaved(AppConfig saved, string revision)
        {
            LoadFrom(saved);
            SavedRevision = revision;
            ImportPending = false;
        }

        public AppConfig SnapshotForTransferPreview()
        {
            var config = new AppConfig
            {
                RootPath = RootPath,
                UsbSyncRootPath = UsbSyncRootPath,
                Devices = DeviceNames(),
                Credentials = new List<CredentialEntry>(),
                IsCredentialCollapsed = IsCredentialCollapsed,
                IsDeviceCollapsed = IsDeviceCollapsed,
                AutoClearClipboard = AutoClearClipboard,
                CaptureMode = CaptureMode,
                WindowLeft = WindowLeft,
                WindowTop = WindowTop,
                LastDevice = LastDevice,
                UiScalePercent = UiScalePercent,
                FolderNamePattern = FolderPattern,
                TrayHintShown = TrayHintShown,
                QuickLinks = QuickLinkCloner.CloneList(QuickLinks),
                DeviceBindings = CloneBindingsList(DeviceBindings),
                PlanModeEnabled = PlanModeEnabled,
                HideVisitedDevices = HideVisitedDevices,
                ReduceMotion = ReduceMotion,
                PrivacyMode = PrivacyMode
            };
            for (int i = 0; i < Credentials.Count; i++)
            {
                CredentialDraft row = Credentials[i];
                config.Credentials.Add(new CredentialEntry
                {
                    Id = row.Id,
                    Title = row.Title,
                    EncryptedSecret = row.Cleared ? string.Empty : row.OriginalSecret,
                    Hotkey = row.Hotkey,
                    NeedsReset = row.Cleared || row.OriginalNeedsReset
                });
            }
            return config;
        }

        private readonly Dictionary<string, string> _knownDeviceIds =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>注入运行时已知稳定 DeviceId（如来自 InspectionPlan/progress.json），首次添加绑定时直接复用，避免破坏既有截图归属。</summary>
        public void SeedKnownDeviceIds(IDictionary<string, string> knownIds)
        {
            if (knownIds == null) return;
            foreach (var kv in knownIds)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    _knownDeviceIds[kv.Key.Trim()] = kv.Value;
            }
        }

        public DeviceBindingEntry GetOrCreateBinding(string deviceName)
        {
            if (string.IsNullOrWhiteSpace(deviceName))
                return null;
            string trimmed = deviceName.Trim();
            for (int i = 0; i < DeviceBindings.Count; i++)
            {
                DeviceBindingEntry b = DeviceBindings[i];
                if (b != null && string.Equals(b.DeviceName, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(b.DeviceId))
                        _knownDeviceIds[trimmed] = b.DeviceId;
                    return b;
                }
            }
            string existingStableId;
            string newId;
            if (_knownDeviceIds.TryGetValue(trimmed, out existingStableId) && !string.IsNullOrWhiteSpace(existingStableId))
            {
                newId = existingStableId;
            }
            else
            {
                var usedIds = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < DeviceBindings.Count; i++)
                {
                    if (DeviceBindings[i] != null && !string.IsNullOrEmpty(DeviceBindings[i].DeviceId))
                        usedIds.Add(DeviceBindings[i].DeviceId);
                }
                foreach (var kv in _knownDeviceIds)
                {
                    if (!string.IsNullOrEmpty(kv.Value))
                        usedIds.Add(kv.Value);
                }
                do
                {
                    newId = "dev-" + Guid.NewGuid().ToString("N").Substring(0, 12);
                } while (usedIds.Contains(newId));
                _knownDeviceIds[trimmed] = newId;
            }
            var created = new DeviceBindingEntry
            {
                DeviceId = newId,
                DeviceName = trimmed
            };
            DeviceBindings.Add(created);
            return created;
        }

        public void SetBinding(string deviceName, string quickLinkId, string credentialId)
        {
            if (string.IsNullOrWhiteSpace(deviceName))
                return;
            string trimmed = deviceName.Trim();
            if (string.IsNullOrEmpty(quickLinkId) && string.IsNullOrEmpty(credentialId))
            {
                // 解绑时保留已知稳定 DeviceId，防止后续重绑换发新 ID
                for (int i = 0; i < DeviceBindings.Count; i++)
                {
                    DeviceBindingEntry b = DeviceBindings[i];
                    if (b != null && string.Equals(b.DeviceName, trimmed, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(b.DeviceId))
                        _knownDeviceIds[trimmed] = b.DeviceId;
                }
                DeviceBindings.RemoveAll(delegate(DeviceBindingEntry b)
                {
                    return b != null && string.Equals(b.DeviceName, trimmed, StringComparison.OrdinalIgnoreCase);
                });
                return;
            }
            DeviceBindingEntry entry = GetOrCreateBinding(trimmed);
            entry.LinkedQuickLinkId = string.IsNullOrEmpty(quickLinkId) ? null : quickLinkId;
            entry.LinkedCredentialId = string.IsNullOrEmpty(credentialId) ? null : credentialId;
        }

        private static List<DeviceBindingEntry> CloneBindingsList(List<DeviceBindingEntry> source)
        {
            var result = new List<DeviceBindingEntry>();
            if (source == null) return result;
            for (int i = 0; i < source.Count; i++)
            {
                if (source[i] != null)
                    result.Add(source[i].Clone());
            }
            return result;
        }
    }
}
