using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using InspectionWidget.Config;

namespace InspectionWidget
{
    /// <summary>
    /// 设备表单列可编辑表格：行序即主面板按钮序，空行允许存在于草稿，
    /// 提交时由 SettingsDraft/SettingsSaveCoordinator 统一要求补全或移除。
    /// </summary>
    public sealed class DeviceEditorControl : UserControl
    {
        private readonly SettingsDraft _draft;
        private readonly DataGridView _grid;
        private readonly BindingSource _bindingSource;
        private readonly ListChangedEventHandler _devicesListChangedHandler;
        private readonly EventHandler _selectionChangedHandler;
        private readonly Label _countLabel;
        private readonly Button _addButton;
        private readonly Button _deleteButton;
        private readonly Button _upButton;
        private readonly Button _downButton;
        private bool _loading;
        private bool _cancellingEdit;
        private bool _hasUncommittedChanges;
        private int _editVersion;
        private string _editOldName;

        public event Action DraftChanged;
        public event Action<string> ValidationFailed;

        public DeviceEditorControl(SettingsDraft draft)
        {
            if (draft == null) throw new ArgumentNullException("draft");
            _draft = draft;
            Dock = DockStyle.Fill;
            BackColor = UiTheme.PageBackColor;

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Margin = new Padding(0),
                BackColor = UiTheme.PageBackColor
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var top = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                BackColor = UiTheme.PageBackColor
            };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _countLabel = new Label
            {
                AutoSize = true,
                Font = UiTheme.BodyFont,
                ForeColor = UiTheme.SecondaryTextColor,
                Text = "共 0 台设备",
                Padding = new Padding(0, 8, 0, 8)
            };
            top.Controls.Add(_countLabel, 0, 0);
            root.Controls.Add(top, 0, 0);

            _grid = UiTheme.GridStyle(new DataGridView
            {
                Dock = DockStyle.Fill,
                AutoGenerateColumns = false,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                AllowUserToOrderColumns = false,
                RowHeadersVisible = true,
                MultiSelect = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                // EditOnEnter 会在 EndEdit/CancelEdit 后因当前单元格仍被选中而立即
                // 重新进入编辑，使 CommitEdit 的 IsCurrentCellInEditMode 检查误判。
                // 保留 F2/输入触发编辑，双击与 Enter 由下方显式接线。
                EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2,
                StandardTab = true,
                AccessibleName = "设备列表"
            });
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "DeviceName",
                HeaderText = "设备名称",
                DataPropertyName = "Name",
                Width = 620,
                MinimumWidth = 220,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
            _bindingSource = new BindingSource { DataSource = _draft.Devices };
            _grid.DataSource = _bindingSource;
            _grid.BorderStyle = BorderStyle.None;
            _grid.CellBeginEdit += OnCellBeginEdit;
            _grid.CellValidating += OnCellValidating;
            _grid.CellEndEdit += OnCellEndEdit;
            _grid.CellValueChanged += OnCellValueChanged;
            _grid.CellDoubleClick += OnCellDoubleClick;
            _grid.KeyDown += OnGridKeyDown;
            _selectionChangedHandler = delegate { UpdateButtons(); };
            _grid.SelectionChanged += _selectionChangedHandler;
            _grid.DataError += OnDataError;
            var gridFrame = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                Padding = new Padding(1),
                BackColor = UiTheme.BorderColor
            };
            gridFrame.Controls.Add(_grid);
            root.Controls.Add(gridFrame, 0, 1);

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0),
                BackColor = UiTheme.PageBackColor,
                Padding = new Padding(0, 8, 0, 0)
            };
            _addButton = UiTheme.PrimaryButton("新增设备");
            _addButton.Width = 96;
            _addButton.AccessibleName = "新增设备";
            _addButton.Click += delegate { AddDevice(); };
            _deleteButton = UiTheme.SecondaryButton("删除");
            _deleteButton.AccessibleName = "删除当前设备";
            _deleteButton.Click += delegate { DeleteDevice(); };
            _upButton = UiTheme.SecondaryButton("上移");
            _upButton.AccessibleName = "当前设备上移";
            _upButton.Click += delegate { MoveDevice(-1); };
            _downButton = UiTheme.SecondaryButton("下移");
            _downButton.AccessibleName = "当前设备下移";
            _downButton.Click += delegate { MoveDevice(1); };
            buttons.Controls.Add(_addButton);
            buttons.Controls.Add(_deleteButton);
            buttons.Controls.Add(_upButton);
            buttons.Controls.Add(_downButton);
            root.Controls.Add(buttons, 0, 2);

            Controls.Add(root);
            _devicesListChangedHandler = delegate
            {
                if (!_loading)
                {
                    _hasUncommittedChanges = true;
                    _editVersion++;
                    UpdateCountAndButtons();
                }
            };
            _draft.Devices.ListChanged += _devicesListChangedHandler;
            UpdateCountAndButtons();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _loading = true;
                _cancellingEdit = true;
                DraftChanged = null;
                ValidationFailed = null;
                if (_devicesListChangedHandler != null)
                    _draft.Devices.ListChanged -= _devicesListChangedHandler;
                if (_grid != null && !_grid.IsDisposed)
                {
                    _grid.CausesValidation = false;
                    _grid.CellBeginEdit -= OnCellBeginEdit;
                    _grid.CellValidating -= OnCellValidating;
                    _grid.CellEndEdit -= OnCellEndEdit;
                    _grid.CellValueChanged -= OnCellValueChanged;
                    _grid.CellDoubleClick -= OnCellDoubleClick;
                    _grid.KeyDown -= OnGridKeyDown;
                    if (_selectionChangedHandler != null)
                        _grid.SelectionChanged -= _selectionChangedHandler;
                    _grid.DataError -= OnDataError;
                    if (_bindingSource != null)
                        _grid.DataSource = null;
                }
                if (_bindingSource != null)
                    _bindingSource.Dispose();
            }
            base.Dispose(disposing);
        }

        public DataGridView Grid
        {
            get { return _grid; }
        }

        /// <summary>最近一次取消单元格编辑的实际结果，供 UI 测试和故障定位使用。</summary>
        public string LastCancelDiagnostic { get; private set; }

        /// <summary>当前是否存在未提交编辑或自上次提交后修改过设备列表。</summary>
        public bool NeedsCommit
        {
            get { return _hasUncommittedChanges || (_grid != null && _grid.IsCurrentCellInEditMode); }
        }

        /// <summary>单调递增编辑版本号，便于导航切页跳过无变化重复提交。</summary>
        public int EditVersion
        {
            get { return _editVersion; }
        }

        public void MarkCommitted()
        {
            _hasUncommittedChanges = false;
        }

        public bool CommitEdit(out string error)
        {
            error = null;
            try
            {
                _grid.EndEdit();
            }
            catch (Exception ex)
            {
                error = "结束设备编辑失败：" + ex.Message;
                return false;
            }
            if (_grid.IsCurrentCellInEditMode)
            {
                int row = _grid.CurrentRow != null ? _grid.CurrentRow.Index + 1 : 0;
                string reason = _grid.CurrentCell != null && !string.IsNullOrEmpty(_grid.CurrentCell.ErrorText)
                    ? _grid.CurrentCell.ErrorText
                    : "输入未通过校验";
                error = "设备管理：第 " + row + " 行" + reason + "，请修正或按 Esc 取消。";
                return false;
            }
            bool ok = ValidateDraft(true, out error);
            if (ok)
                _hasUncommittedChanges = false;
            return ok;
        }

        /// <summary>
        /// 结束当前设备单元格编辑并丢弃输入。Windows 上 CancelEdit 偶尔只丢弃
        /// 绑定值而仍停留在编辑态；此时先把编辑控件文本恢复为原值再 EndEdit，
        /// 避免把取消内容提交。取消期间不校验、不触发改名和 dirty。
        /// </summary>
        public bool CancelCurrentEdit()
        {
            if (!_grid.IsCurrentCellInEditMode)
            {
                _editOldName = null;
                LastCancelDiagnostic = "CancelEdit=skipped; EndEdit=false; editing=false";
                return true;
            }

            string original = _editOldName;
            int rowIndex = _grid.CurrentRow != null ? _grid.CurrentRow.Index : -1;
            bool cancelCalled = false;
            bool endCalled = false;
            _cancellingEdit = true;
            try
            {
                Control editingControl = _grid.EditingControl;
                if (editingControl != null)
                    editingControl.Text = original ?? string.Empty;

                _grid.CancelEdit();
                cancelCalled = true;

                if (_grid.IsCurrentCellInEditMode)
                {
                    // CancelEdit 没有退出编辑态：恢复进入编辑时的文本再 EndEdit。
                    // 此时 OnCellValidating 会跳过校验，确保非法输入也能安全退出。
                    editingControl = _grid.EditingControl;
                    if (editingControl != null)
                        editingControl.Text = original ?? string.Empty;
                    else if (_grid.CurrentCell != null)
                        _grid.CurrentCell.Value = original;
                    _grid.EndEdit();
                    endCalled = true;
                }

                // 个别 Windows 组合只丢弃编辑控件文本而未回滚绑定值。取消完成后
                // 以进入编辑时的值覆盖模型和单元格，保证草稿与显示一致。
                if (!_grid.IsCurrentCellInEditMode && rowIndex >= 0
                    && rowIndex < _draft.Devices.Count)
                {
                    DeviceDraftItem item = _draft.Devices[rowIndex];
                    if (item != null && !string.Equals(item.Name, original, StringComparison.Ordinal))
                        item.Name = original;
                    if (rowIndex < _grid.Rows.Count)
                        _grid.Rows[rowIndex].Cells[0].Value = original;
                }
            }
            catch (Exception ex)
            {
                LastCancelDiagnostic = "取消设备编辑失败：" + ex.Message;
                return false;
            }
            finally
            {
                _cancellingEdit = false;
                _editOldName = null;
                if (_grid.CurrentRow != null)
                    _grid.CurrentRow.ErrorText = string.Empty;
                if (_grid.CurrentCell != null)
                    _grid.CurrentCell.ErrorText = string.Empty;
            }

            bool editing = _grid.IsCurrentCellInEditMode;
            LastCancelDiagnostic = "CancelEdit=" + cancelCalled
                + "; EndEdit=" + endCalled + "; editing=" + editing;
            return !editing;
        }

        /// <summary>O(n) 两遍校验：草稿操作允许空行，真正保存时不允许。</summary>
        public bool ValidateDraft(bool allowBlank, out string error)
        {
            error = null;
            int count = _draft.Devices.Count;
            var names = new string[count];
            for (int i = 0; i < count; i++)
                names[i] = _draft.Devices[i] == null ? null : _draft.Devices[i].Name;

            int errorIndex;
            string validation = DeviceNameValidator.ValidateAllWithIndex(names, allowBlank, out errorIndex);
            if (validation == null)
                return true;

            if (errorIndex >= 0 && errorIndex < count)
            {
                string badName = names[errorIndex];
                if (string.IsNullOrWhiteSpace(badName))
                    error = "设备管理：第 " + (errorIndex + 1) + " 行设备名称不能为空，请填写或移除该行。";
                else
                    error = "设备管理：第 " + (errorIndex + 1) + " 行「" + badName + "」——" + validation;
                SelectRow(errorIndex);
            }
            else
            {
                error = "设备管理：" + validation;
            }
            return false;
        }

        public void FocusFirstRow()
        {
            if (_draft.Devices.Count == 0)
            {
                _addButton.Focus();
                return;
            }
            SelectRow(Math.Max(0, _grid.CurrentRow != null ? _grid.CurrentRow.Index : 0));
            _grid.Focus();
        }

        private void AddDevice()
        {
            string error;
            if (!CommitEdit(out error))
            {
                ReportValidation(error);
                return;
            }
            _loading = true;
            try
            {
                int index = _draft.AddBlankDevice();
                SelectRow(index);
            }
            finally
            {
                _loading = false;
            }
            RaiseChanged();
            UpdateCountAndButtons();
            _grid.Focus();
            _grid.BeginEdit(true);
        }

        private void DeleteDevice()
        {
            string error;
            if (!CommitEdit(out error))
            {
                ReportValidation(error);
                return;
            }
            int index = _grid.CurrentRow != null ? _grid.CurrentRow.Index : -1;
            if (index < 0)
                return;
            _loading = true;
            try
            {
                _draft.RemoveDeviceAt(index);
                if (_draft.Devices.Count > 0)
                    SelectRow(Math.Min(index, _draft.Devices.Count - 1));
            }
            finally
            {
                _loading = false;
            }
            RaiseChanged();
            UpdateCountAndButtons();
            _grid.Focus();
        }

        private void MoveDevice(int delta)
        {
            string error;
            if (!CommitEdit(out error))
            {
                ReportValidation(error);
                return;
            }
            int index = _grid.CurrentRow != null ? _grid.CurrentRow.Index : -1;
            if (!_draft.MoveDevice(index, delta))
                return;
            RaiseChanged();
            SelectRow(index + delta);
            _grid.Focus();
        }

        private void OnCellBeginEdit(object sender, DataGridViewCellCancelEventArgs e)
        {
            _editOldName = _draft.Devices[e.RowIndex] == null
                ? null : _draft.Devices[e.RowIndex].Name;
            _grid.Rows[e.RowIndex].ErrorText = string.Empty;
        }

        private void OnCellValidating(object sender, DataGridViewCellValidatingEventArgs e)
        {
            if (_cancellingEdit)
                return;

            string proposed = e.FormattedValue == null ? string.Empty : e.FormattedValue.ToString();
            if (string.IsNullOrWhiteSpace(proposed))
                return;

            var others = new System.Collections.Generic.List<string>();
            for (int i = 0; i < _draft.Devices.Count; i++)
            {
                if (i != e.RowIndex)
                    others.Add(_draft.Devices[i] == null ? null : _draft.Devices[i].Name);
            }
            string error = DeviceNameValidator.Validate(proposed, others);
            if (error != null)
            {
                e.Cancel = true;
                string message = "设备管理：第 " + (e.RowIndex + 1) + " 行——" + error;
                _grid.Rows[e.RowIndex].ErrorText = error;
                ReportValidation(message);
            }
        }

        private void OnCellEndEdit(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count)
            {
                _editOldName = null;
                return;
            }
            if (_cancellingEdit || e.RowIndex >= _draft.Devices.Count)
            {
                _editOldName = null;
                _grid.Rows[e.RowIndex].ErrorText = string.Empty;
                return;
            }

            string newName = _draft.Devices[e.RowIndex] == null
                ? null : _draft.Devices[e.RowIndex].Name;
            if (!string.Equals(_editOldName, newName, StringComparison.Ordinal))
                _draft.ApplyDeviceRename(_editOldName, newName);
            _editOldName = null;
            _grid.Rows[e.RowIndex].ErrorText = string.Empty;
            RaiseChanged();
        }

        private void OnCellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            // 行头序号、列头及行/列删除也会触发 CellValueChanged；这些不是设备名
            // 数据变化。若不过滤，下面更新 HeaderCell.Value 会再次进入本事件，
            // 在 Windows 上形成无界递归并导致 StackOverflowException。
            if (_loading || _cancellingEdit || e.RowIndex < 0 || e.ColumnIndex < 0)
                return;
            RaiseChanged();
        }

        private void OnCellDoubleClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex >= 0 && e.ColumnIndex >= 0 && !_grid.IsCurrentCellInEditMode)
                _grid.BeginEdit(true);
        }

        private void OnGridKeyDown(object sender, KeyEventArgs e)
        {
            // Enter 在非编辑态直接进入编辑；编辑态仍交给网格原生提交/移动行为。
            if (e.KeyCode == Keys.Enter && !_grid.IsCurrentCellInEditMode
                && _grid.CurrentCell != null)
            {
                _grid.BeginEdit(true);
                e.SuppressKeyPress = true;
                e.Handled = true;
            }
        }

        private void OnDataError(object sender, DataGridViewDataErrorEventArgs e)
        {
            e.ThrowException = false;
            string detail = e.Exception != null ? e.Exception.Message : "未知错误";
            ReportValidation("设备表格输入无法提交：" + detail);
        }

        private void SelectRow(int index)
        {
            if (index < 0 || index >= _grid.Rows.Count)
                return;
            _grid.CurrentCell = _grid.Rows[index].Cells[0];
            _grid.Rows[index].Selected = true;
        }

        private void UpdateCountAndButtons()
        {
            if (_loading) return;
            UpdateCountAndButtonsCore();
        }

        private void UpdateCountAndButtonsCore()
        {
            _countLabel.Text = "共 " + _draft.Devices.Count + " 台设备";
            UpdateButtons();
            for (int i = 0; i < _grid.Rows.Count; i++)
            {
                string rowNumber = (i + 1).ToString();
                if (!string.Equals(_grid.Rows[i].HeaderCell.Value as string, rowNumber,
                    StringComparison.Ordinal))
                {
                    _grid.Rows[i].HeaderCell.Value = rowNumber;
                }
            }
        }

        private void UpdateButtons()
        {
            int index = _grid.CurrentRow != null ? _grid.CurrentRow.Index : -1;
            _deleteButton.Enabled = index >= 0;
            _upButton.Enabled = index > 0;
            _downButton.Enabled = index >= 0 && index < _draft.Devices.Count - 1;
        }

        private void RaiseChanged()
        {
            _hasUncommittedChanges = true;
            _editVersion++;
            UpdateCountAndButtonsCore();
            Action handler = DraftChanged;
            if (handler != null) handler();
        }

        private void ReportValidation(string error)
        {
            Action<string> handler = ValidationFailed;
            if (handler != null) handler(error);
        }
    }
}
