using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SQLiteView
{
    public partial class SqliteViewForm : Form
    {
        // 儲存目前開啟資料庫的路徑。
        private string _dbPath;

        // 嘗試載入 SQLite 提供者時使用的元件名稱，支援兩種常見的 assembly 名稱。
        private const string ProviderAssemblyNames = "System.Data.SQLite, System.Data.SQLite.Core"; // try both

        // 反射快取 SQLite 相關型別，避免每次都重複查找。
        private Type _sqliteConnectionType;
        private Type _sqliteDataAdapterType;
        private Type _sqliteCommandBuilderType;

        // 目前資料表的 DataAdapter 與 DataTable，提供後續更新資料庫使用。
        private DbDataAdapter _dataAdapter;
        private DataTable _currentDataTable;
        private string _currentTableName;

        // 搜尋結果的資料表快取，可在清除搜尋時重置為原始資料。
        private DataTable _originalDataTable;

        // 記錄目前是否正在搜尋模式中，以便在清除時還原原始資料。
        private bool _isSearchActive;

        // 建構函式：初始化視窗元件，並檢查 SQLite 提供者是否可用。
        public SqliteViewForm()
        {
            InitializeComponent();

            try
            {
                // 初始化時檢查是否能解析 System.Data.SQLite 類型，若找不到則稍後再顯示錯誤訊息。
                EnsureProviderTypes();
            }
            catch (Exception ex)
            {
                // 不直接丟出例外，讓使用者在實際操作資料庫時才收到明確錯誤提示。
                _sqliteConnectionType = null;
                _sqliteDataAdapterType = null;
                _sqliteCommandBuilderType = null;
            }
        }

        // 確認 SQLite 相關型別已存在，若不存在則透過反射載入對應 assembly。
        private void EnsureProviderTypes()
        {
            if (_sqliteConnectionType != null)
                return;

            // 先嘗試直接依照 known assembly/type 名稱取得型別。
            _sqliteConnectionType = Type.GetType("System.Data.SQLite.SQLiteConnection, System.Data.SQLite")
                ?? Type.GetType("System.Data.SQLite.SQLiteConnection, System.Data.SQLite.Core");

            _sqliteDataAdapterType = Type.GetType("System.Data.SQLite.SQLiteDataAdapter, System.Data.SQLite")
                ?? Type.GetType("System.Data.SQLite.SQLiteDataAdapter, System.Data.SQLite.Core");

            _sqliteCommandBuilderType = Type.GetType("System.Data.SQLite.SQLiteCommandBuilder, System.Data.SQLite")
                ?? Type.GetType("System.Data.SQLite.SQLiteCommandBuilder, System.Data.SQLite.Core");

            // 若上面的反射查找失敗，再從 assembly 名稱手動載入，並透過 GetType 取得實際型別。
            if (_sqliteConnectionType == null || _sqliteDataAdapterType == null || _sqliteCommandBuilderType == null)
            {
                try
                {
                    var asmNames = new[] { "System.Data.SQLite", "System.Data.SQLite.Core" };
                    foreach (var name in asmNames)
                    {
                        try
                        {
                            var asm = Assembly.Load(name);
                            if (asm != null)
                            {
                                if (_sqliteConnectionType == null)
                                    _sqliteConnectionType = asm.GetType("System.Data.SQLite.SQLiteConnection");
                                if (_sqliteDataAdapterType == null)
                                    _sqliteDataAdapterType = asm.GetType("System.Data.SQLite.SQLiteDataAdapter");
                                if (_sqliteCommandBuilderType == null)
                                    _sqliteCommandBuilderType = asm.GetType("System.Data.SQLite.SQLiteCommandBuilder");
                            }
                        }
                        catch { /* ignore load failures */ }
                    }
                }
                catch { }
            }

            if (_sqliteConnectionType == null || _sqliteDataAdapterType == null || _sqliteCommandBuilderType == null)
            {
                // 如果仍找不到相關型別，則清空快取並丟出明確錯誤，讓呼叫端顯示提示。
                _sqliteConnectionType = null;
                _sqliteDataAdapterType = null;
                _sqliteCommandBuilderType = null;
                throw new InvalidOperationException("System.Data.SQLite provider not found. Please install the System.Data.SQLite NuGet package.");
            }
        }

        // 建立 SQLite 連線物件，並使用指定的連線字串連接資料庫。
        private DbConnection CreateConnection(string connectionString)
        {
            EnsureProviderTypes();
            var conn = (DbConnection)Activator.CreateInstance(_sqliteConnectionType, new object[] { connectionString });
            return conn;
        }

        // 建立資料表的 Select DataAdapter，並把查詢命令設定到 adapter 上。
        private DbDataAdapter CreateDataAdapter(DbConnection conn, string selectSql)
        {
            EnsureProviderTypes();
            var da = (DbDataAdapter)Activator.CreateInstance(_sqliteDataAdapterType);

            // 使用連線建立 Command，然後指定 SQL 查詢語法。
            var selectCmd = conn.CreateCommand();
            selectCmd.CommandText = selectSql;
            da.SelectCommand = selectCmd;
            da.MissingSchemaAction = MissingSchemaAction.AddWithKey;

            return da;
        }

        // 建立 SQLiteCommandBuilder，讓 DataAdapter 能自動產生 Insert/Update/Delete SQL。
        private object CreateCommandBuilder(DbDataAdapter adapter)
        {
            EnsureProviderTypes();
            var builder = Activator.CreateInstance(_sqliteCommandBuilderType);

            // 透過反射設定 CommandBuilder 的 DataAdapter 屬性，讓它知道要管理哪個 adapter。
            var prop = _sqliteCommandBuilderType.GetProperty("DataAdapter", _sqliteDataAdapterType) ?? _sqliteCommandBuilderType.GetProperty("DataAdapter", BindingFlags.Public | BindingFlags.Instance);

            if (prop != null)
            {
                prop.SetValue(builder, adapter);
            }
            return builder;
        }

        // 點選「開啟資料庫」按鈕時執行，讓使用者選取 .db 檔案並載入資料表列表。
        private async void btnOpen_Click(object sender, EventArgs e)
        {
            if (openFileDialog1.ShowDialog() != DialogResult.OK)
                return;

            _dbPath = openFileDialog1.FileName;
            lblPath.Text = _dbPath;
            cmbTables.Items.Clear();
            dataGridView1.DataSource = null;
            _currentDataTable = null;
            _dataAdapter = null;
            _currentTableName = null;
            _originalDataTable = null;
            _isSearchActive = false;
            txtSearch.Clear();

            try
            {
                // 在背景執行緒中讀取資料表清單，避免 UI 卡住。
                var tables = await Task.Run(() => GetTableNames(_dbPath));
                foreach (var t in tables)
                    cmbTables.Items.Add(t);

                if (cmbTables.Items.Count > 0)
                    cmbTables.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to open database: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 建立範例資料庫，從 SQL 腳本建立表格及資料內容。
        private async void btnCreateSample_Click(object sender, EventArgs e)
        {
            try
            {
                // 取得應用程式執行目錄，通常是 bin\Debug 或 bin\Release。
                var projectDir = AppDomain.CurrentDomain.BaseDirectory;
                var dbPath = Path.Combine(projectDir, "sample.db");

                // 若資料庫已存在，先詢問是否覆蓋，避免意外刪除原有資料。
                if (File.Exists(dbPath))
                {
                    var res = MessageBox.Show($"sample.db already exists at {dbPath}. Overwrite?", "Overwrite?", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (res != DialogResult.Yes)
                        return;
                    File.Delete(dbPath);
                }

                // 讀取專案資料夾中的 SQL 腳本，提供初始化資料表與測試資料。
                var sqlFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..\\..\\sample_data.sql");
                if (!File.Exists(sqlFile))
                {
                    // 如果路徑不在專案資料夾中，改為直接在執行目錄中尋找。
                    sqlFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sample_data.sql");
                }

                if (!File.Exists(sqlFile))
                {
                    MessageBox.Show("sample_data.sql not found in application folder.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                var sql = File.ReadAllText(sqlFile);

                // 背景執行腳本建立資料庫。
                await Task.Run(() => CreateDatabaseFromScript(dbPath, sql));

                MessageBox.Show("sample.db created at: " + dbPath, "Created", MessageBoxButtons.OK, MessageBoxIcon.Information);

                // 建立完成後自動載入新資料庫，並顯示所有資料表。
                _dbPath = dbPath;
                lblPath.Text = _dbPath;
                cmbTables.Items.Clear();
                dataGridView1.DataSource = null;
                _originalDataTable = null;
                _isSearchActive = false;
                txtSearch.Clear();

                var tables = GetTableNames(_dbPath);
                foreach (var t in tables)
                    cmbTables.Items.Add(t);
                if (cmbTables.Items.Count > 0)
                    cmbTables.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to create sample DB: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 當使用者選擇不同資料表時，載入該資料表內容到 DataGridView。
        private void cmbTables_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (cmbTables.SelectedItem == null)
                return;

            var table = cmbTables.SelectedItem.ToString();
            LoadTableAsync(table);
        }

        // 非同步載入指定資料表，避免在 UI 執行緒中執行大型讀取作業。
        private async void LoadTableAsync(string tableName)
        {
            try
            {
                var dt = await Task.Run(() => LoadTable(_dbPath, tableName));
                _currentDataTable = dt;
                _originalDataTable = dt.Copy();
                _isSearchActive = false;
                dataGridView1.DataSource = _currentDataTable;
                _currentTableName = tableName;
                txtSearch.Clear();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to load table: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 讀取 SQLite 資料庫中的所有資料表名稱，排除 sqlite_ 系統表。
        private string[] GetTableNames(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("Database file not found", path);

            try
            {
                EnsureProviderTypes();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("SQLite provider not available: " + ex.Message);
            }

            // 以唯讀模式開啟資料庫，查詢 sqlite_master 取得使用者表格清單。
            using (var conn = CreateConnection($"Data Source={path};Version=3;Read Only=True;"))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
                    using (var rdr = cmd.ExecuteReader())
                    {
                        var list = new System.Collections.Generic.List<string>();
                        while (rdr.Read())
                            list.Add(rdr.GetString(0));
                        return list.ToArray();
                    }
                }
            }
        }

        // 依據資料表名稱載入資料，並建立 DataAdapter 以支援後續存檔更新。
        private DataTable LoadTable(string path, string tableName)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("Database file not found", path);

            try
            {
                EnsureProviderTypes();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("SQLite provider not available: " + ex.Message);
            }

            // 建立資料庫連線與 Select Adapter，讀取整張表格資料。
            var conn = CreateConnection($"Data Source={path};Version=3;");
            var da = CreateDataAdapter(conn, $"SELECT * FROM \"{tableName}\";");

            var dt = new DataTable();
            da.FillSchema(dt, SchemaType.Source);
            da.Fill(dt);

            // 建立 CommandBuilder，讓 adapter 能自動產生更新 SQL，供 Save 時使用。
            var builder = CreateCommandBuilder(da);

            // 儲存 adapter 供後續更新資料庫使用。
            _dataAdapter = da as DbDataAdapter;

            return dt;
        }

        // 當使用者按下搜尋時，依據文字內容過濾目前資料表內的資料列。
        private void btnSearch_Click(object sender, EventArgs e)
        {
            SearchCurrentTable();
        }

        // 當使用者在搜尋框按下 Enter 时，也執行相同的搜尋邏輯。
        private void txtSearch_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                SearchCurrentTable();
            }
        }

        // 清除搜尋條件並恢復目前資料表的完整資料。
        private void btnClearSearch_Click(object sender, EventArgs e)
        {
            if (_originalDataTable == null || _currentDataTable == null)
                return;

            txtSearch.Clear();
            _isSearchActive = false;
            _currentDataTable = _originalDataTable.Copy();
            dataGridView1.DataSource = _currentDataTable;
        }

        // 將目前資料表依據搜尋字串篩選出符合條件的資料列。
        private void SearchCurrentTable()
        {
            if (_originalDataTable == null)
            {
                MessageBox.Show("Please open a table before searching.", "Info", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var keyword = txtSearch.Text.Trim();
            if (string.IsNullOrEmpty(keyword))
            {
                btnClearSearch_Click(null, null);
                return;
            }

            var filtered = _originalDataTable.Clone();
            foreach (DataRow row in _originalDataTable.Rows)
            {
                bool matched = false;
                foreach (DataColumn column in _originalDataTable.Columns)
                {
                    var value = row[column]?.ToString();
                    if (!string.IsNullOrEmpty(value) && value.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        matched = true;
                        break;
                    }
                }

                if (matched)
                {
                    filtered.ImportRow(row);
                }
            }

            _isSearchActive = true;
            _currentDataTable = filtered;
            dataGridView1.DataSource = _currentDataTable;
        }

        // 儲存使用者對 DataGridView 的修改，並更新 SQLite 資料庫。
        private void btnSave_Click(object sender, EventArgs e)
        {
            if (_dataAdapter == null || _currentDataTable == null)
            {
                MessageBox.Show("Nothing to save.", "Info", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                // 若資料表沒有主鍵，執行 Update 可能會有不正確或不可靠的結果，所以先提醒使用者。
                if (_currentDataTable.PrimaryKey == null || _currentDataTable.PrimaryKey.Length == 0)
                {
                    var res = MessageBox.Show("Table has no primary key columns defined. Saving changes may not work correctly. Continue?", "Warning", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (res != DialogResult.Yes)
                        return;
                }

                // 只更新實際被修改過的資料列，避免覆蓋其他未變更內容。
                var changes = _currentDataTable.GetChanges();
                if (changes == null)
                {
                    MessageBox.Show("No changes to save.", "Info", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                _dataAdapter.Update(changes);
                _currentDataTable.AcceptChanges();

                MessageBox.Show("Save successful.", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to save changes: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 根據 SQL 腳本建立資料庫，常用於初始化範例資料庫。
        private void CreateDatabaseFromScript(string dbPath, string sqlScript)
        {
            try
            {
                EnsureProviderTypes();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("SQLite provider not available: " + ex.Message);
            }

            // 以 SQLite 連線建立資料庫，並逐段執行 SQL 語句。
            using (var conn = CreateConnection($"Data Source={dbPath};Version=3;"))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    // 簡單粗略地依據分號分割 SQL，適合用於範例資料腳本。
                    var parts = sqlScript.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var part in parts)
                    {
                        var t = part.Trim();
                        if (string.IsNullOrEmpty(t))
                            continue;
                        cmd.CommandText = t + ";";
                        cmd.ExecuteNonQuery();
                    }
                }
            }
        }
    }
}
