using System;
using System.Collections.Generic;
using InspectionWidget.Config;

namespace InspectionWidget.Presentation.Settings
{
    /// <summary>
    /// 设置窗口的后台保存冻结快照（纯数据，禁止携带任何 WinForms 控件引用）。
    /// </summary>
    public sealed class SettingsSaveSnapshot
    {
        public AppConfig DraftConfig;
        public List<string> DeviceNames;
        public List<CredentialRowCollector.RowInput> CredentialInputs;
        public List<QuickLinkEntry> QuickLinks;
        public List<DeviceBindingEntry> DeviceBindings;
        public string RootPath;
        public string UsbSyncRootPath;
        public string FolderPattern;
        public bool AutoClearClipboard;
        public int UiScalePercent;
        public CaptureMode CaptureMode;
        public bool PlanModeEnabled;
        public bool HideVisitedDevices;
        public bool ReduceMotion;
        public bool PrivacyMode;
        public string SavedRevision;
        public bool ImportPending;
        public List<DeviceRenameRecord> PendingRenames;
        public bool PendingImportDeviceReplace;
    }

    /// <summary>
    /// 设置窗口草稿驱动 Presenter：管理页面按需创建状态、滚动/焦点缓存、
    /// 无副作用冻结快照与导航脏标记。可在无窗体环境直接单测。
    /// </summary>
    public sealed class SettingsPresenter
    {
        private readonly bool[] _pageBuilt;
        private readonly int[] _pageScrollY;
        private readonly Func<int, bool> _buildPage;
        private int _contentVersion;

        public SettingsPresenter(int pageCount, Func<int, bool> buildPage)
        {
            if (pageCount <= 0) throw new ArgumentOutOfRangeException("pageCount");
            _pageBuilt = new bool[pageCount];
            _pageScrollY = new int[pageCount];
            _buildPage = buildPage;
        }

        public int ContentVersion
        {
            get { return _contentVersion; }
        }

        public void IncrementContentVersion()
        {
            _contentVersion++;
        }

        public bool IsPageBuilt(int index)
        {
            return index >= 0 && index < _pageBuilt.Length && _pageBuilt[index];
        }

        public void MarkPageBuilt(int index)
        {
            if (index >= 0 && index < _pageBuilt.Length)
                _pageBuilt[index] = true;
        }

        public bool EnsurePageBuilt(int index)
        {
            if (index < 0 || index >= _pageBuilt.Length)
                return false;
            if (_pageBuilt[index])
                return true;
            if (_buildPage != null && _buildPage(index))
            {
                _pageBuilt[index] = true;
                return true;
            }
            return false;
        }

        public void SaveScrollY(int index, int scrollY)
        {
            if (index >= 0 && index < _pageScrollY.Length)
                _pageScrollY[index] = Math.Max(0, scrollY);
        }

        public int GetScrollY(int index)
        {
            if (index >= 0 && index < _pageScrollY.Length)
                return _pageScrollY[index];
            return 0;
        }

        /// <summary>在 UI 线程冻结完整草稿快照，供后台串行校验与落盘。</summary>
        public static SettingsSaveSnapshot FreezeSnapshot(
            SettingsDraft draft,
            List<CredentialRowCollector.RowInput> credentialInputs)
        {
            if (draft == null) throw new ArgumentNullException("draft");
            AppConfig snap = draft.SnapshotForTransferPreview();
            var credsCopy = new List<CredentialRowCollector.RowInput>();
            if (credentialInputs != null)
            {
                for (int i = 0; i < credentialInputs.Count; i++)
                {
                    CredentialRowCollector.RowInput src = credentialInputs[i];
                    if (src == null) continue;
                    credsCopy.Add(new CredentialRowCollector.RowInput
                    {
                        Id = src.Id,
                        Title = src.Title,
                        OriginalSecret = src.OriginalSecret,
                        Hotkey = src.Hotkey,
                        OriginalNeedsReset = src.OriginalNeedsReset,
                        IsNew = src.IsNew,
                        Cleared = src.Cleared,
                        NewPlainText = src.NewPlainText
                    });
                }
            }
            var bindingsCopy = new List<DeviceBindingEntry>();
            if (draft.DeviceBindings != null)
            {
                for (int i = 0; i < draft.DeviceBindings.Count; i++)
                {
                    if (draft.DeviceBindings[i] != null)
                        bindingsCopy.Add(draft.DeviceBindings[i].Clone());
                }
            }
            return new SettingsSaveSnapshot
            {
                DraftConfig = snap,
                DeviceNames = new List<string>(draft.DeviceNames()),
                CredentialInputs = credsCopy,
                QuickLinks = QuickLinkCloner.CloneList(draft.QuickLinks),
                DeviceBindings = bindingsCopy,
                RootPath = draft.RootPath,
                UsbSyncRootPath = draft.UsbSyncRootPath,
                FolderPattern = draft.FolderPattern,
                AutoClearClipboard = draft.AutoClearClipboard,
                UiScalePercent = draft.UiScalePercent,
                CaptureMode = draft.CaptureMode,
                PlanModeEnabled = draft.PlanModeEnabled,
                HideVisitedDevices = draft.HideVisitedDevices,
                ReduceMotion = draft.ReduceMotion,
                PrivacyMode = draft.PrivacyMode,
                SavedRevision = draft.SavedRevision,
                ImportPending = draft.ImportPending,
                PendingRenames = new List<DeviceRenameRecord>(draft.PendingDeviceRenames),
                PendingImportDeviceReplace = draft.PendingImportDeviceReplace
            };
        }
    }
}
