using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace FIA01_Pallet
{
    public partial class Form1 : Form
    {
        private readonly StringBuilder _scanBuffer = new StringBuilder(64);
        private DateTime _lastKeyTime = DateTime.MinValue;
        private readonly HashSet<string> _boxSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private const int SCAN_DEBOUNCE_MS = 350;
        private string _lastAcceptedCode = null;
        private DateTime _lastAcceptedAt = DateTime.MinValue;
        private const int REPORT_DUP_DAYS = 7;  // 檢查近x天報表箱號去重

        public Form1()
        {
            InitializeComponent();

            // 設定 DGV 字體
            dataGridView1.DefaultCellStyle.Font = new Font("Microsoft JhengHei", 12F, FontStyle.Regular);
            dataGridView1.ColumnHeadersDefaultCellStyle.Font = new Font("Microsoft JhengHei", 12F, FontStyle.Bold);
            dataGridView1.RowTemplate.Height = 32;

            this.KeyPreview = true;
            this.KeyPress += Form1_KeyPress;

            timer1.Interval = 1000;
            timer1.Tick += timer1_Tick;
            timer1.Start();

            btnSave.Click += btnSave_Click;
            btnClear.Click += btnClear_Click;
            txtPalletSN.KeyDown += txtPalletSN_KeyDown;

            dataGridView1.ReadOnly = true;
            dataGridView1.AllowUserToAddRows = false;
            dataGridView1.EditMode = DataGridViewEditMode.EditProgrammatically;
            dataGridView1.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            dataGridView1.MultiSelect = false;

            txtScanNum.ReadOnly = true;
            txtScanNum.Text = "0";
        }

        #region 計時器顯示時間
        private void timer1_Tick(object sender, EventArgs e)
        {
            lblRealTime.Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        }
        #endregion

        #region 棧板序號輸入後按 Enter 驗證
        private void txtPalletSN_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                var pallet = txtPalletSN.Text.Trim();

                // 棧板序號為空：現在改為由「第一箱自動帶入棧板號」，這裡不再跳錯誤
                if (string.IsNullOrWhiteSpace(pallet))
                {
                    return;
                }

                // 只有在使用者真的有手動輸入棧板號時，才檢查格式
                if (!ValidateCartonOrPalletSN(pallet, out string err))
                {
                    MessageBox.Show($"棧板序號格式錯誤：{err}", "Validate",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    txtPalletSN.Focus();
                    txtPalletSN.SelectAll();
                    return;
                }

                SetPalletLocked(true);        // 鎖定棧板欄位
                _scanBuffer.Clear();
                dataGridView1.Focus();        // 等待後續箱號掃描
                e.Handled = true;
            }
        }
        #endregion

        #region 條碼槍鍵盤楔入攔截
        private void Form1_KeyPress(object sender, KeyPressEventArgs e)
        {
            if (_lastKeyTime != DateTime.MinValue && (DateTime.Now - _lastKeyTime).TotalMilliseconds > 800)
                _scanBuffer.Clear();
            _lastKeyTime = DateTime.Now;

            if (e.KeyChar == (char)Keys.Enter)
            {
                if (txtPalletSN.Focused) { _scanBuffer.Clear(); return; }

                var code = _scanBuffer.ToString().Trim();
                _scanBuffer.Clear();
                if (string.IsNullOrWhiteSpace(code)) return;

                // 先讀出目前棧板號文字（可能為空字串）
                string pallet = txtPalletSN.Text.Trim();

                // 若使用者有手動輸入棧板號，則檢查其格式；但不再強制要求一定要先輸入
                if (!string.IsNullOrWhiteSpace(pallet))
                {
                    if (!ValidateCartonOrPalletSN(pallet, out string perr))
                    {
                        MessageBox.Show($"棧板序號格式錯誤：{perr}", "Validate", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        txtPalletSN.Focus();
                        txtPalletSN.SelectAll();
                        return;
                    }

                    // 若掃到的碼與棧板號相同，直接忽略
                    if (code.Equals(pallet, StringComparison.OrdinalIgnoreCase))
                        return;
                }

                // 除顫抖（僅針對最近一次入列的相同碼）
                if (!string.IsNullOrEmpty(_lastAcceptedCode) &&
                    code.Equals(_lastAcceptedCode, StringComparison.OrdinalIgnoreCase) &&
                    (DateTime.Now - _lastAcceptedAt).TotalMilliseconds <= SCAN_DEBOUNCE_MS)
                {
                    return;
                }

                // 格式驗證（作為箱號使用）
                if (!ValidateCartonOrPalletSN(code, out string cerr))
                {
                    MessageBox.Show($"箱號格式錯誤：{cerr}", "Validate", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                // 如果目前棧板號尚未設定，第一個合法箱號直接當作棧板號
                if (string.IsNullOrWhiteSpace(pallet))
                {
                    txtPalletSN.Text = code;
                    SetPalletLocked(true);
                    pallet = code;
                }

                // 僅箱號檢查 ±5 天
                if (!TryParseCartonDate(code, out DateTime cartonDate, out string derr))
                {
                    MessageBox.Show($"箱號日期解析失敗：{derr}", "Validate", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                // 檢查「加入本次箱號後」DGV 內最早/最晚日期跨度是否 <= 5 天
                if (!WouldKeepDateSpanWithinFiveDays(cartonDate, out DateTime afterMin, out DateTime afterMax, out double spanDays))
                {
                    MessageBox.Show(
                        $"箱號日期跨度超出允許範圍（{spanDays:0} 天 > 5 天）。\n" +
                        $"最早：{afterMin:yyyy-MM-dd}，最晚：{afterMax:yyyy-MM-dd}\n" +
                        $"將不入列。",
                        "Validate",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    return;
                }

                // 近 x 天報表去重
                if (ExistsInRecentReports(code, REPORT_DUP_DAYS, out string foundDate, out string foundFile))
                {
                    MessageBox.Show(
                        $"此箱號已存在報表中：{foundDate}（檔案：{foundFile}）。",
                        "Duplicate in Reports",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    return;
                }

                // 整場次去重：已掃過則靜默忽略
                if (_boxSet.Contains(code))
                    return;

                dataGridView1.Rows.Add(pallet, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), code);
                _boxSet.Add(code);

                txtScanNum.Text = dataGridView1.Rows.Count.ToString();
                _lastAcceptedCode = code;
                _lastAcceptedAt = DateTime.Now;
                return;
            }

            if (!char.IsControl(e.KeyChar))
                _scanBuffer.Append(e.KeyChar);
        }
        #endregion

        /// <summary>
        /// 模擬把 newDate 加入 DGV 後，檢查最早與最晚日期的跨度是否 <= 5 天。
        /// 若會超過，回傳 false，並帶出加入後的 newMin/newMax 與跨度天數.
        /// </summary>
        private bool WouldKeepDateSpanWithinFiveDays(
            DateTime newDate,
            out DateTime newMinDate,
            out DateTime newMaxDate,
            out double spanDays)
        {
            DateTime? minD = null, maxD = null;

            foreach (DataGridViewRow row in dataGridView1.Rows)
            {
                if (row.IsNewRow) continue;

                var label = Convert.ToString(row.Cells[2].Value)?.Trim();
                if (string.IsNullOrEmpty(label)) continue;

                if (TryParseCartonDate(label, out DateTime d, out _))
                {
                    if (minD == null || d.Date < minD.Value) minD = d.Date;
                    if (maxD == null || d.Date > maxD.Value) maxD = d.Date;
                }
            }

            // 若目前尚無任何資料，加入 newDate 後仍只有單一日期，必然合規
            if (minD == null || maxD == null)
            {
                newMinDate = newDate.Date;
                newMaxDate = newDate.Date;
                spanDays = 0;
                return true;
            }

            // 假設把 newDate 也加入後的最小/最大與跨度
            newMinDate = (newDate.Date < minD.Value) ? newDate.Date : minD.Value;
            newMaxDate = (newDate.Date > maxD.Value) ? newDate.Date : maxD.Value;
            spanDays = (newMaxDate - newMinDate).TotalDays;

            return spanDays <= 5.0;
        }

        #region 清除
        private void btnClear_Click(object sender, EventArgs e)
        {
            ClearAllFields();
        }

        private void ClearAllFields()
        {
            txtPalletSN.Clear();
            txtScanNum.Text = "0";
            dataGridView1.Rows.Clear();
            _boxSet.Clear();
            _scanBuffer.Clear();
            _lastAcceptedCode = null;
            _lastAcceptedAt = DateTime.MinValue;

            SetPalletLocked(true);   // 保持鎖定
            txtPalletSN.Focus();
        }
        #endregion

        #region 儲存 CSV（同日合併、避免重複標題）
        private void btnSave_Click(object sender, EventArgs e)
        {
            if (dataGridView1.Rows.Count == 0)
            {
                MessageBox.Show("無資料可儲存。", "Save", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string baseDir = Path.Combine(Application.StartupPath, "report");
            Directory.CreateDirectory(baseDir);
            string file = Path.Combine(baseDir, DateTime.Now.ToString("yyyyMMdd") + ".csv");

            try
            {
                bool writeHeader = !File.Exists(file) || new FileInfo(file).Length == 0;

                using (var sw = new StreamWriter(file, append: true, Encoding.UTF8))
                {
                    if (writeHeader)
                        sw.WriteLine("PalletSN,Timestamp,LabelSN");

                    foreach (DataGridViewRow row in dataGridView1.Rows)
                    {
                        if (row.IsNewRow) continue;
                        string pallet = Convert.ToString(row.Cells[0].Value)?.Trim() ?? "";
                        string ts = Convert.ToString(row.Cells[1].Value)?.Trim() ?? "";
                        string label = Convert.ToString(row.Cells[2].Value)?.Trim() ?? "";
                        sw.WriteLine($"{pallet},{ts},{label}");
                    }
                }

                MessageBox.Show($"儲存完成：{file}", "Save", MessageBoxButtons.OK, MessageBoxIcon.Information);
                ClearAllFields();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"儲存失敗：{ex.Message}", "Save", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        #endregion

        // 鎖定/解鎖 棧板序號輸入欄
        private void SetPalletLocked(bool locked)
        {
            txtPalletSN.ReadOnly = locked;    // 鎖定內容
            txtPalletSN.TabStop = !locked;   
        }

        #region 規則驗證與日期解析
        private bool ValidateCartonOrPalletSN(string sn, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(sn))
            {
                error = "空字串";
                return false;
            }

            sn = sn.Trim();
            if (sn.Length != 10)
            {
                error = "長度須為 10 碼";
                return false;
            }

            if (!sn.StartsWith("SE", StringComparison.OrdinalIgnoreCase))
            {
                error = "必須以 SE 開頭";
                return false;
            }

            string yy = sn.Substring(2, 2);
            if (!int.TryParse(yy, out int _))
            {
                error = "年份格式錯誤（YY）";
                return false;
            }

            char mc = sn[4];
            if (!((mc >= '1' && mc <= '9') || mc == 'A' || mc == 'B' || mc == 'C'))
            {
                error = "月份碼須為 1-9 或 A/B/C";
                return false;
            }

            string dd = sn.Substring(5, 2);
            if (!int.TryParse(dd, out int day) || day < 1 || day > 31)
            {
                error = "日期格式錯誤（DD）";
                return false;
            }

            string tail = sn.Substring(7, 3);
            foreach (char c in tail)
            {
                if (!char.IsDigit(c) && !(c >= 'A' && c <= 'Z'))
                {
                    error = "流水號須為 0-9 或 A-Z";
                    return false;
                }
            }

            return true;
        }

        private bool TryParseCartonDate(string sn, out DateTime date, out string error)
        {
            date = DateTime.MinValue;
            error = "";
            if (!ValidateCartonOrPalletSN(sn, out error))
                return false;

            int year = 2000 + int.Parse(sn.Substring(2, 2));
            char mcode = sn[4];
            int month = (mcode >= '1' && mcode <= '9') ? (mcode - '0')
                        : (mcode == 'A' ? 10 : (mcode == 'B' ? 11 : 12));
            int day = int.Parse(sn.Substring(5, 2));

            try
            {
                date = new DateTime(year, month, day);
                return true;
            }
            catch (Exception ex)
            {
                error = "日期無效：" + ex.Message;
                return false;
            }
        }
        #endregion

        #region 近 x 天報表箱號重覆檢查
        /// <summary>
        /// 檢查 report 目錄下，近 days 天的 yyyymmdd.csv 是否存在相同 LabelSN。
        /// 檔案格式：PalletSN,Timestamp,LabelSN（標題列可能存在）
        /// </summary>
        private bool ExistsInRecentReports(string labelSn, int days, out string foundDate, out string foundFile)
        {
            foundDate = "";
            foundFile = "";

            try
            {
                string baseDir = Path.Combine(Application.StartupPath, "report");
                if (!Directory.Exists(baseDir)) return false;

                DateTime today = DateTime.Today;
                DateTime startDate = today.AddDays(-Math.Abs(days)); // 包含 today

                // 依檔名 yyyymmdd.csv 篩選日期區間（若檔名不符格式，略過）
                var files = Directory.EnumerateFiles(baseDir, "*.csv", SearchOption.TopDirectoryOnly)
                                     .Where(p =>
                                     {
                                         string name = Path.GetFileNameWithoutExtension(p);
                                         if (name.Length != 8) return false;
                                         if (!DateTime.TryParseExact(name, "yyyyMMdd",
                                                System.Globalization.CultureInfo.InvariantCulture,
                                                System.Globalization.DateTimeStyles.None,
                                                out DateTime fileDate)) return false;
                                         return fileDate >= startDate && fileDate <= today;
                                     })
                                     .OrderByDescending(p => p);

                foreach (var file in files)
                {
                    var lines = File.ReadAllLines(file, Encoding.UTF8);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var line = lines[i].Trim();
                        if (string.IsNullOrEmpty(line)) continue;

                        // 略過標題
                        if (i == 0 && line.StartsWith("PalletSN", StringComparison.OrdinalIgnoreCase))
                            continue;

                        // 以逗號分隔（本案欄位不含逗號）
                        var parts = line.Split(',');
                        if (parts.Length < 3) continue;

                        string label = parts[2].Trim();
                        if (label.Equals(labelSn, StringComparison.OrdinalIgnoreCase))
                        {
                            foundFile = Path.GetFileName(file);
                            string datePart = Path.GetFileNameWithoutExtension(file);
                            foundDate = DateTime.TryParseExact(datePart, "yyyyMMdd",
                                System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.None, out var d)
                                ? d.ToString("yyyy-MM-dd")
                                : datePart;
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // 任何 I/O 例外不阻斷流程，視為未找到
            }

            return false;
        }
        #endregion
    }
}
