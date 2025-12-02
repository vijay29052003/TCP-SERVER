using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using TCP_Server;
using Excel = Microsoft.Office.Interop.Excel;

namespace TCP_Server
{
    public partial class Form1 : Form
    {
        private readonly MyTcpServer _server;
        private bool _serverConnected;
        // Store mapping of client IDs to display in comboBox1
        private readonly HashSet<string> _knownClientIds = new HashSet<string>();
        private string _lastSelectedClientId;
        // Ensure resetButton is declared (should match designer)
        private readonly System.Windows.Forms.Button _resetButton;
        // Reference to the Client_status form
        private readonly string _excelFilePath;
        private Excel.Application _excelApp;
        private Excel.Workbook _workbook;
        private Excel.Worksheet _worksheet;
        private bool _disposed;

        public Form1()
        {
            try
            {
                // Set up Excel file path first
                _excelFilePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    "tcp status.xlsx");

                LogToFile("Initializing Form1 components...");
                InitializeComponent();

                LogToFile("Creating TCP server instance...");
                _server = new MyTcpServer(IPAddress.Any.ToString());
                _server.MessageReceived += Server_MessageReceived;
                _server.ClientMessageReceived += Server_ClientMessageReceived;

                // Find the resetButton from the designer controls if not already assigned
                var found = Controls.Find("resetButton", true);
                if (found.Length > 0 && found[0] is System.Windows.Forms.Button btn)
                {
                    _resetButton = btn;
                }

                // Listen for selection changes
                comboBox1.SelectedIndexChanged += ComboBox1_SelectedIndexChanged;

                // Add GET button handler
                if (button2 != null)
                {
                    button2.Click += Button2_Click; // GET status
                }

                if (_resetButton != null)
                {
                    _resetButton.Click += ResetButton_Click;
                }

                // Initialize Excel application asynchronously but do not block UI
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await InitializeExcelAppAsync();
                        LogToFile("Excel initialization completed successfully.");
                    }
                    catch (Exception ex)
                    {
                        LogToFile($"Error initializing Excel: {ex.Message}");
                    }
                });

                LogToFile("Form1 initialization completed successfully.");
            }
            catch (Exception ex)
            {
                string error = $"Error initializing Form1: {ex}";
                LogToFile(error);
                MessageBox.Show(error, "Initialization Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                throw;
            }
        }

        private enum LogLevel
        {
            INFO,
            DEBUG,
            WARNING,
            ERROR
        }

        private void LogToFile(string message,
                             LogLevel level = LogLevel.INFO,
                             [CallerMemberName] string methodName = "",
                             [CallerLineNumber] int lineNumber = 0)
        {
            try
            {
                string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
                string levelStr = level.ToString().PadRight(7);
                string source = $"{methodName}:{lineNumber}";

                // Clean up the message
                message = message?.Trim() ?? "";

                // Format: [TIME] [LEVEL] [SOURCE] message
                string logMessage = $"[{timestamp}] [{levelStr}] [{source,-20}] {message}";

                // Write to console with color coding
                ConsoleColor originalColor = Console.ForegroundColor;
                switch (level)
                {
                    case LogLevel.ERROR:
                        Console.ForegroundColor = ConsoleColor.Red;
                        break;
                    case LogLevel.WARNING:
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        break;
                    case LogLevel.DEBUG:
                        Console.ForegroundColor = ConsoleColor.Cyan;
                        break;
                    default:
                        Console.ForegroundColor = ConsoleColor.White;
                        break;
                }

                Console.WriteLine(logMessage);
                Console.ForegroundColor = originalColor;

                // Write to file on Desktop
                string desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string logFile = Path.Combine(desktopPath, "tcp_server.log");

                // Rotate log file if it gets too large (5MB)
                if (File.Exists(logFile) && new FileInfo(logFile).Length > 5 * 1024 * 1024)
                {
                    string backupFile = Path.Combine(desktopPath, $"tcp_server_{DateTime.Now:yyyyMMdd_HHmmss}.log");
                    File.Move(logFile, backupFile);
                }

                File.AppendAllText(logFile, logMessage + Environment.NewLine);
                Debug.WriteLine(logMessage);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [ERROR] Failed to write log: {ex.Message}");
            }
        }

        // Helper methods for different log levels
        private void LogInfo(string message, [CallerMemberName] string methodName = "", [CallerLineNumber] int lineNumber = 0)
            => LogToFile(message, LogLevel.INFO, methodName, lineNumber);

        private void LogDebug(string message, [CallerMemberName] string methodName = "", [CallerLineNumber] int lineNumber = 0)
            => LogToFile(message, LogLevel.DEBUG, methodName, lineNumber);

        private void LogWarning(string message, [CallerMemberName] string methodName = "", [CallerLineNumber] int lineNumber = 0)
        {
            LogToFile(message, LogLevel.WARNING, methodName, lineNumber);
        }

        private void LogError(string message, [CallerMemberName] string methodName = "", [CallerLineNumber] int lineNumber = 0)
            => LogToFile(message, LogLevel.ERROR, methodName, lineNumber);

        private void LogMessage(string message, [CallerMemberName] string methodName = "")
        {
            LogInfo(message, methodName);
        }

        /// <summary>
        /// Tries to attach to a running Excel instance or create a new Excel.Application if none exists.
        /// Also opens (or creates) the workbook at _excelFilePath and gets a prepared worksheet.
        /// This method is defensive about read-only / locked files and uses a temp-save-and-copy when necessary.
        /// </summary>
        private async Task<bool> InitializeExcelAppAsync()
        {

            if (!string.IsNullOrWhiteSpace(_excelFilePath) && _workbook != null && _excelApp != null) return true;

            try
            {
                LogToFile("InitializeExcelAppAsync: attempting to attach to running Excel instance...");

                // Attempt to attach to a running Excel instance (if Excel already opened the file)
                try
                {
                    object runningExcel = null;
                    try
                    {
                        runningExcel = Marshal.GetActiveObject("Excel.Application");
                    }
                    catch (COMException)
                    {
                        runningExcel = null;
                    }

                    if (runningExcel != null)
                    {
                        _excelApp = runningExcel as Excel.Application;
                        LogToFile("Attached to running Excel instance.");
                    }
                }
                catch (Exception ex)
                {
                    LogToFile($"Attach to running Excel failed: {ex.Message}");
                }

                // If not attached, create a new instance
                if (_excelApp == null)
                {
                    _excelApp = new Excel.Application
                    {
                        DisplayAlerts = false,
                        Visible = false
                    };
                    LogToFile("Created new Excel.Application instance.");
                }

                // Open or create workbook
                if (File.Exists(_excelFilePath))
                {
                    LogToFile($"Workbook exists. Trying to open workbook: {_excelFilePath}");

                    bool opened = false;
                    Excel.Workbook workbook = null;

                    // Try to open normally (read/write) first   
                    try
                    {
                        workbook = _excelApp.Workbooks.Open(_excelFilePath, ReadOnly: false);
                        opened = true;
                        LogToFile("Opened workbook in read/write mode.");
                    }
                    catch (Exception ex)
                    {
                        LogToFile($"Could not open workbook read/write: {ex.Message}. Trying read-only open.");
                        try
                        {
                            workbook = _excelApp.Workbooks.Open(_excelFilePath, ReadOnly: true);
                            opened = true;
                            LogToFile("Opened workbook in read-only mode (file may be locked).");
                        }
                        catch (Exception ex2)
                        {
                            LogToFile($"Failed to open workbook even in read-only mode: {ex2.Message}");
                        }
                    }

                    if (opened && workbook != null)
                    {
                        _workbook = workbook;
                    }
                }
                else
                {
                    LogToFile("Workbook does not exist. Creating new workbook.");
                    _workbook = _excelApp.Workbooks.Add();
                    await Task.Run(() => _workbook.SaveAs(_excelFilePath)).ConfigureAwait(false);
                    LogToFile($"Created and saved new workbook at {_excelFilePath}");
                }

                // Get the first worksheet or create one named "Client Status "
                if (_workbook != null)
                {
                    try
                    {
                        // Try to find a worksheet named "Client Status"
                        Excel.Worksheet ws = null;
                        try
                        {
                            ws = (Excel.Worksheet)_workbook.Worksheets.Cast<Excel.Worksheet>().FirstOrDefault(s => s.Name.Equals("Client Status", StringComparison.OrdinalIgnoreCase));
                        }
                        catch { ws = null; }

                        if (ws == null)
                        {
                            if (_workbook.Worksheets.Count >= 1)
                                ws = (Excel.Worksheet)_workbook.Worksheets[1];
                            else
                                ws = (Excel.Worksheet)_workbook.Worksheets.Add();

                            try
                            {
                                ws.Name = "Client Status";
                            }
                            catch
                            {
                                // Ignore rename errors if a sheet already has that name
                            }
                        }

                        _worksheet = ws;

                        // If new/empty sheet, initialize headers
                        if (_worksheet.Cells[1, 1].Value2 == null)
                        {
                            InitializeExcelWorksheet(_worksheet);
                            try
                            {
                                _workbook.Save();
                            }
                            catch (Exception ex)
                            {
                                LogToFile($"Save after initializing worksheet failed: {ex.Message}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogToFile($"Error preparing worksheet: {ex.Message}");
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                LogToFile($"Error initializing Excel: {ex.Message}");
                CleanupExcel();
                return false;
            }
        }

        private void CleanupExcel()
        {
            if (_disposed) return;

            try
            {
                if (_workbook != null)
                {
                    try
                    {
                        if (!_workbook.Saved)
                        {
                            try
                            {
                                _workbook.Save();
                            }
                            catch (Exception ex)
                            {
                                LogToFile($"Workbook save during cleanup failed: {ex.Message}");
                            }
                        }
                        _workbook.Close(false);
                        Marshal.ReleaseComObject(_workbook);
                    }
                    finally
                    {
                        _workbook = null;
                    }
                }

                if (_excelApp != null)
                {
                    try
                    {
                        _excelApp.Quit();
                        Marshal.ReleaseComObject(_excelApp);
                    }
                    finally
                    {
                        _excelApp = null;
                    }
                }
            }
            catch (Exception ex)
            {
                LogError($"Error during Excel cleanup: {ex.Message}");
            }
            finally
            {
                _disposed = true;
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        private void InitializeExcelWorksheet(Excel.Worksheet worksheet)
        {
            try
            {
                // Add title
                Excel.Range titleRange = worksheet.Range["A1"];
                titleRange.Value = "CLIENT STATUS";
                titleRange.Font.Bold = true;
                titleRange.Font.Size = 16;
                titleRange.HorizontalAlignment = Excel.XlHAlign.xlHAlignCenter;
                worksheet.Range["A1:F1"].Merge();

                // Add table headers
                string[] headers = { "S.NO", "CLIENT ID", "RTC STATUS", "RS485", "GPS", "FLASH" };
                for (int i = 0; i < headers.Length; i++)
                {
                    worksheet.Cells[2, i + 1] = headers[i];
                }

                // Format table headers
                Excel.Range headerRange = worksheet.Range["A2:F2"];
                headerRange.Font.Bold = true;
                headerRange.Interior.Color = ColorTranslator.ToOle(Color.LightGray);
                headerRange.Borders.LineStyle = Excel.XlLineStyle.xlContinuous;

                // Autofit columns
                worksheet.Columns.AutoFit();
            }
            catch (Exception ex)
            {
                LogToFile($"InitializeExcelWorksheet error: {ex.Message}");
            }
        }

        /// <summary>
        /// Gets the next available row by using End(xlUp). Use as fallback if needed.
        /// (Kept for backward compatibility but primary logic uses End(xlUp) directly).
        /// </summary>
        private int GetNextAvailableRow(Excel.Worksheet worksheet)
        {
            // NEW: guard against null worksheet
            if (worksheet == null)
            {
                LogToFile("GetNextAvailableRow: worksheet is null, returning default row 3.");
                return 3;
            }

            int row = 3; // Start after headers
            try
            {
                while (worksheet.Cells[row, 1].Value2 != null)
                {
                    row++;
                }
            }
            catch
            {
                // In case of COM error, return current row value
            }
            return row;
        }

        /// <summary>
        /// Updates the file on disk robustly: tries to edit via attached/running Excel instance when possible.
        /// If the file is locked or open read-only, writes to a temp file then copies back (best-effort).
        /// This version uses End(xlUp) to find last row, and forces Excel UI refresh so changes are visible when minimized/restored.
        /// </summary>
        private async Task UpdateExcelWithCurrentStatusAsync()
        {
            if (string.IsNullOrEmpty(_excelFilePath))
            {
                LogToFile("Excel file path is not set");
                return;
            }

            // Grab UI values safely
            string clientId = "";
            string rtcStatus = "";
            string rs485 = "";
            string gps = "";
            string flash = "";

            if (textBox1.InvokeRequired)
            {
                textBox1.Invoke((MethodInvoker)delegate
                {
                    clientId = textBox1.Text;
                    rtcStatus = textBox2.Text;
                    rs485 = textBox3.Text;
                    gps = textBox4.Text;
                    flash = textBox5.Text;
                });
            }
            else
            {
                clientId = textBox1.Text;
                rtcStatus = textBox2.Text;
                rs485 = textBox3.Text;
                gps = textBox4.Text;
                flash = textBox5.Text;
            }

            await Task.Run(() =>
            {
                Excel.Application localExcel = null;
                Excel.Workbook localWb = null;
                Excel.Worksheet localWs = null;
                bool localExcelCreated = false;
                bool openedReadOnly = false;
                string tempFile = null;

                try
                {
                    LogToFile("UpdateExcelWithCurrentStatusAsync: starting.");

                    // Try attach to running Excel
                    try
                    {
                        object runningExcel = null;
                        try
                        {
                            runningExcel = Marshal.GetActiveObject("Excel.Application");
                        }
                        catch (COMException)
                        {
                            runningExcel = null;
                        }

                        if (runningExcel != null)
                        {
                            localExcel = runningExcel as Excel.Application;
                            LogToFile("Attached to running Excel for update.");
                        }
                    }
                    catch (Exception ex)
                    {
                        LogToFile($"Attach to running Excel failed: {ex.Message}");
                    }

                    // If no running Excel, create one
                    if (localExcel == null)
                    {
                        localExcel = new Excel.Application { DisplayAlerts = false, Visible = false };
                        localExcelCreated = true;
                        LogToFile("Created new Excel instance for update.");
                    }

                    bool fileExists = File.Exists(_excelFilePath);

                    if (fileExists)
                    {
                        try
                        {
                            localWb = localExcel.Workbooks.Open(_excelFilePath, ReadOnly: false);
                            LogToFile("Opened workbook read/write.");
                        }
                        catch (Exception exOpen)
                        {
                            LogToFile($"Open in read/write failed: {exOpen.Message}. Trying read-only open.");
                            try
                            {
                                localWb = localExcel.Workbooks.Open(_excelFilePath, ReadOnly: true);
                                openedReadOnly = true;
                                LogToFile("Opened workbook read-only (file is locked by another process).");
                            }
                            catch (Exception exOpen2)
                            {
                                LogToFile($"Open read-only also failed: {exOpen2.Message}. Will create temp workbook and save to temp file.");
                                // We'll create a new workbook and later try to copy
                                localWb = localExcel.Workbooks.Add();
                            }
                        }
                    }
                    else
                    {
                        localWb = localExcel.Workbooks.Add();
                        LogToFile("Workbook did not exist; created new workbook.");
                    }

                    // Find or create worksheet "Client Status"
                    try
                    {
                        // Try to find by name (robust)
                        localWs = null;
                        foreach (Excel.Worksheet sh in localWb.Worksheets)
                        {
                            try
                            {
                                if (string.Equals(sh.Name, "Client Status", StringComparison.OrdinalIgnoreCase))
                                {
                                    localWs = sh;
                                    break;
                                }
                            }
                            catch { /* ignore individual sheet errors */ }
                        }

                        if (localWs == null)
                        {
                            // If workbook has sheets, pick the first; otherwise add
                            if (localWb.Worksheets.Count >= 1)
                                localWs = (Excel.Worksheet)localWb.Worksheets[1];
                            else
                                localWs = (Excel.Worksheet)localWb.Worksheets.Add();

                            try
                            {
                                localWs.Name = "Client Status";
                            }
                            catch { /* ignore rename errors */ }

                            InitializeExcelWorksheet(localWs);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogToFile($"Error locating/creating worksheet: {ex.Message}");
                    }

                    // If worksheet is STILL null, bail out gracefully (prevents NullReference)
                    if (localWs == null)
                    {
                        LogToFile("UpdateExcelWithCurrentStatusAsync: worksheet is null, skipping row write.");
                    }
                    else
                    {
                        // --- Robust last-row detection using End(xlUp) ---
                        int lastRow = 3; // default start row (after headers)
                        try
                        {
                            Excel.Range lastCell = null;
                            // Use the worksheet's last row via End(xlUp)
                            var rowsCount = localWs.Rows.Count;
                            lastCell = localWs.Cells[rowsCount, 1].End(Excel.XlDirection.xlUp);
                            int candidate = 2;
                            try
                            {
                                candidate = lastCell != null ? lastCell.Row : 2;
                            }
                            catch { candidate = 2; }

                            // If candidate is header row (2), next free is 3
                            lastRow = Math.Max(candidate + 1, 3);
                        }
                        catch (Exception ex)
                        {
                            LogToFile($"End(xlUp) detection failed, falling back to GetNextAvailableRow: {ex.Message}");
                            try
                            {
                                lastRow = GetNextAvailableRow(localWs);
                            }
                            catch { lastRow = 3; }
                        }

                        int rowNum = lastRow - 2;

                        // Write data into the determined row
                        try
                        {
                            localWs.Cells[lastRow, 1] = rowNum;
                            localWs.Cells[lastRow, 2] = clientId;
                            localWs.Cells[lastRow, 3] = rtcStatus;
                            localWs.Cells[lastRow, 4] = rs485;
                            localWs.Cells[lastRow, 5] = gps;
                            localWs.Cells[lastRow, 6] = flash;

                            Excel.Range dataRange = localWs.Range[$"A{lastRow}:F{lastRow}"];
                            dataRange.HorizontalAlignment = Excel.XlHAlign.xlHAlignCenter;
                            dataRange.Borders.LineStyle = Excel.XlLineStyle.xlContinuous;
                        }
                        catch (Exception ex)
                        {
                            LogToFile($"Error writing data to worksheet: {ex.Message}");
                        }
                    }

                    // Attempt to save normally
                    if (!fileExists)
                    {
                        try
                        {
                            localWb.SaveAs(_excelFilePath);
                            LogToFile($"Saved new workbook to {_excelFilePath}");
                        }
                        catch (Exception ex)
                        {
                            LogToFile($"SaveAs failed for new workbook: {ex.Message}");
                        }
                    }
                    else
                    {
                        if (!openedReadOnly)
                        {
                            try
                            {
                                localWb.Save();
                                LogToFile("Workbook saved successfully.");
                            }
                            catch (Exception ex)
                            {
                                LogToFile($"Workbook.Save failed: {ex.Message}. Will try temp-save-and-copy method.");
                                openedReadOnly = true; // fallback to temp copy
                            }
                        }

                        if (openedReadOnly)
                        {
                            // Save to temp file and attempt to replace original
                            try
                            {
                                tempFile = Path.Combine(Path.GetDirectoryName(_excelFilePath), $"temp_{DateTime.Now:yyyyMMddHHmmss}_{Path.GetFileName(_excelFilePath)}");
                                localWb.SaveAs(tempFile);
                                LogToFile($"Saved workbook to temp file: {tempFile}");

                                // Try to copy over original (best-effort)
                                try
                                {
                                    File.Copy(tempFile, _excelFilePath, true);
                                    LogToFile("Copied temp file over original file successfully.");
                                    File.Delete(tempFile);
                                }
                                catch (Exception exCopy)
                                {
                                    LogToFile($"Could not copy temp file over original: {exCopy.Message}. Temp file kept at: {tempFile}");
                                }
                            }
                            catch (Exception exTemp)
                            {
                                LogToFile($"Temp SaveAs failed: {exTemp.Message}");
                            }
                        }
                    }

                    // If attached to a running Excel instance, nudge Excel to refresh UI so changes are visible when restored
                    try
                    {
                        if (!localExcelCreated && localExcel != null)
                        {
                            try { localExcel.ScreenUpdating = true; } catch { }
                            try { localExcel.Calculate(); } catch { }

                            // Try to scroll the active window to the new row (makes row visible when window is restored)
                            try
                            {
                                var win = localExcel.ActiveWindow;
                                if (win != null)
                                {
                                    // if we actually computed a lastRow above, it will be visible;
                                    // if worksheet was null, ScrollRow will just stay as-is
                                    win.ScrollRow = 3;
                                }
                            }
                            catch { /* not critical if this fails */ }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogToFile($"UI refresh attempt failed: {ex.Message}");
                    }

                    // If we created a private Excel instance, close it to release locks.
                    if (localExcelCreated)
                    {
                        try
                        {
                            localWb.Close(false);
                        }
                        catch { }
                        try
                        {
                            localExcel.Quit();
                        }
                        catch { }
                    }

                    LogToFile("UpdateExcelWithCurrentStatusAsync: finished successfully.");
                }
                catch (Exception ex)
                {
                    LogToFile($"Error in UpdateExcelWithCurrentStatusAsync: {ex}");
                }
                finally
                {
                    // Release COM objects in reverse order (only those we created)
                    try
                    {
                        if (localWs != null) Marshal.ReleaseComObject(localWs);
                    }
                    catch { }
                    try
                    {
                        if (localWb != null) Marshal.ReleaseComObject(localWb);
                    }
                    catch { }
                    try
                    {
                        if (localExcel != null && localExcel != _excelApp) Marshal.ReleaseComObject(localExcel);
                    }
                    catch { }

                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
            });
        }

        private void SelectClientFromMessage(string message)
        {
            if (message == null) return;

            int dollarIndex = message.IndexOf('$');
            if (dollarIndex < 0) return;

            int hashIndex = message.IndexOf('#', dollarIndex + 1);
            if (hashIndex <= dollarIndex + 1) return;

            //  Take everything between $ and # EXACTLY as it appears
            string clientId = message.Substring(dollarIndex + 1, hashIndex - dollarIndex - 1);

            // If there is literally nothing between $ and #, then ignore
            if (clientId.Length == 0) return;

            // Do NOT trim, do NOT split – keep EXACT text

            if (comboBox1.InvokeRequired)
            {
                comboBox1.BeginInvoke(new Action<string>(SelectClientById), clientId);
            }
            else
            {
                SelectClientById(clientId);
            }
        }

        /// <summary>
        /// Ensures the given clientId is in comboBox1,
        /// inserts it at top (index 0), and selects it.
        /// </summary>
        private void SelectClientById(string clientId)
        {
            if (string.IsNullOrWhiteSpace(clientId)) return;

            // Track known clients
            if (!_knownClientIds.Contains(clientId))
            {
                _knownClientIds.Add(clientId);
            }

            // If it's not already in the comboBox, insert at the top so it is "first"
            if (!comboBox1.Items.Contains(clientId))
            {
                comboBox1.Items.Insert(0, clientId);
            }

            // Select this client
            comboBox1.SelectedItem = clientId;
            _lastSelectedClientId = clientId;
        }

        // ------------------------------------------------------------------------------

        // Update known clients list and combo box
        private void UpdateKnownClients(string clientId, bool isConnected)
        {
            LogToFile($"Updating known clients - Client: {clientId}, Connected: {isConnected}");
            try
            {
                // Update known clients list
                if (isConnected && !_knownClientIds.Contains(clientId))
                {
                    _knownClientIds.Add(clientId);
                    Debug.WriteLine($"[+] Added client to known clients: {clientId}");
                }
                else if (!isConnected)
                {
                    _knownClientIds.Remove(clientId);
                    Debug.WriteLine($"[-] Removed client from known clients: {clientId}");
                }

                // Update the combo box on the UI thread
                if (comboBox1.InvokeRequired)
                {
                    comboBox1.BeginInvoke(new Action(UpdateClientComboBox));
                }
                else
                {
                    UpdateClientComboBox();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ERROR] UpdateKnownClients failed: {ex}");
            }
        }

        // Update comboBox1 with new client IDs
        private void UpdateClientComboBox()
        {
            LogToFile("Updating client combo box with known client IDs");
            var ids = _server.GetKnownClientIds();
            comboBox1.Invoke((MethodInvoker)(() =>
            {
                var previous = comboBox1.SelectedItem as string;

                comboBox1.Items.Clear();
                foreach (var id in ids)
                {
                    comboBox1.Items.Add(id);
                }

                // Prefer to keep the previous selected client if still available
                if (!string.IsNullOrEmpty(previous) && comboBox1.Items.Contains(previous))
                {
                    comboBox1.SelectedItem = previous;
                    _lastSelectedClientId = previous;
                }
                else if (comboBox1.Items.Count > 0 && comboBox1.SelectedIndex == -1)
                {
                    comboBox1.SelectedIndex = 0;
                    _lastSelectedClientId = comboBox1.SelectedItem?.ToString();
                }
            }));
        }

        // When a new client ID is mapped, update comboBox1 immediately
        private void Server_MessageReceived(object sender, string message)
        {
            LogMessage($"[Server] {message}");
            // No longer update comboBox1 here; selection is controlled in Server_ClientMessageReceived
        }

        // When a client message is received, handle client ID and update comboBox1 immediately
        private async void Server_ClientMessageReceived(object sender, string message)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated || string.IsNullOrEmpty(message))
                {
                    LogToFile("Invalid message received - form disposed, handle not created, or empty message");
                    return;
                }

                // 🔴 Auto-select client from this message (uses $...#)
                SelectClientFromMessage(message);

                // Log the message with client information
                string clientInfo = sender != null ? $" from {sender}" : "";
                string safeMessage = message.Length > 500 ? message.Substring(0, 500) + "..." : message;
                LogMessage($"Received message{clientInfo}: {safeMessage}");

                // Log detailed message analysis for debugging  
                LogToFile($"Message details - Length: {message.Length}, Contains $: {message.Contains("$")}, Contains #: {message.Contains("#")}");

                // Update client connection status
                if (message.Contains("connected") && message.Contains("Client ID:"))
                {
                    await Task.Run(() =>
                    {
                        try
                        {
                            int start = message.IndexOf("Client ID:", StringComparison.OrdinalIgnoreCase);
                            if (start >= 0)
                            {
                                start += 10; // Length of "Client ID:"
                                int end = message.IndexOf(' ', start);
                                if (end < 0) end = message.Length;

                                string clientId = end > start ? message.Substring(start, end - start).Trim() : string.Empty;
                                if (!string.IsNullOrWhiteSpace(clientId))
                                {
                                    UpdateKnownClients(clientId, true);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"Error processing connected message: {ex.Message}");
                        }
                    });
                }
                else if (message.Contains("disconnected") && message.Contains("Client ID:"))
                {
                    await Task.Run(() =>
                    {
                        try
                        {
                            int start = message.IndexOf("Client ID:", StringComparison.OrdinalIgnoreCase);
                            if (start >= 0)
                            {
                                start += 10; // Length of "Client ID:"
                                int end = message.IndexOf(' ', start);
                                if (end < 0) end = message.Length;

                                string clientId = end > start ? message.Substring(start, end - start).Trim() : string.Empty;
                                if (!string.IsNullOrWhiteSpace(clientId))
                                {
                                    UpdateKnownClients(clientId, false);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"Error processing disconnected message: {ex.Message}");
                        }
                    });
                }
            }

            catch (Exception ex)
            {
                LogMessage($"Error in Server_ClientMessageReceived: {ex.Message}");
            }

            // LED logic: set LED color based on client message
            if (message.Contains("LED ON"))
            {
                await Task.Run(() =>
                {
                    ledPictureBox?.Invoke((MethodInvoker)(() =>
                    {
                        ledPictureBox.Image = Properties.Resources.on_led;
                    }));
                });
            }
            else if (message.Contains("LED OFF"))
            {
                await Task.Run(() =>
                {
                    ledPictureBox?.Invoke((MethodInvoker)(() =>
                    {
                        ledPictureBox.Image = Properties.Resources.off_led;
                    }));
                });
            }

            // If a new client connects, send $GETID#
            if (message.Contains("connected"))
            {
                await Task.Run(async () =>
                {
                    foreach (var id in _server.GetKnownClientIds())
                    {
                        await _server.SendToClientByIdAsync(id, "$GETID#");
                    }
                });
            }

            // If this is a status response, update the table
            if (message.Contains("$1") || message.Contains("$0"))
            {
                await Task.Run(() =>
                {
                    var start = message.IndexOf('$');
                    var end = message.LastIndexOf('$');
                    if (start != -1 && end > start)
                    {
                        var statusStr = message.Substring(start + 1, end - start - 1);
                        var parts = statusStr.Split(',');
                        if (parts.Length == 5)
                        {
                            tableLayoutPanel1.Invoke((MethodInvoker)(() =>
                            {
                                textBox1.Text = _lastSelectedClientId ?? "";
                                textBox2.Text = parts[0] == "1" ? "OK" : "FAIL";
                                textBox3.Text = parts[1] == "1" ? "OK" : "FAIL";
                                textBox4.Text = parts[2] == "1" ? "OK" : "FAIL";
                                textBox5.Text = parts[3] == "1" ? "OK" : "FAIL";

                                // Automatically update Excel with the new status
                                _ = UpdateExcelWithCurrentStatusAsync().ContinueWith(t =>
                                {
                                    if (t.Exception != null)
                                    {
                                        LogToFile($"Error in automatic Excel update: {t.Exception.InnerException?.Message}");
                                    }
                                }, TaskScheduler.Default);
                            }));
                        }
                    }
                });
            }

            // If this is a RESET response, show confirmation (optional)
            if (message.Contains("$RESET#"))
            {
                await Task.Run(() =>
                {
                    MessageBox.Show("Client reset successful!", "RESET", MessageBoxButtons.OK, MessageBoxIcon.Information);
                });
            }
        }

        // When a client is selected
        private void ComboBox1_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (comboBox1.SelectedIndex != -1)
            {
                _lastSelectedClientId = comboBox1.SelectedItem.ToString();
            }
        }

        // GET status button
        private async void Button2_Click(object sender, EventArgs e)
        {
            LogToFile($"GET Status button clicked for client: {_lastSelectedClientId ?? "None"}");
            if (_lastSelectedClientId != null)
            {
                try
                {
                    await _server.SendToClientByIdAsync(_lastSelectedClientId, "$GETSTATUS#");
                }
                catch (Exception ex)
                {
                    LogToFile($"Error sending GETSTATUS to client {_lastSelectedClientId}: {ex.Message}");
                    MessageBox.Show($"Failed to send GETSTATUS: {ex.Message}", "Error",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        // RESET button
        private async void ResetButton_Click(object sender, EventArgs e)
        {
            LogToFile($"RESET button clicked for client: {_lastSelectedClientId ?? "None"}");
            if (_lastSelectedClientId != null)
            {
                try
                {
                    // Send the RESET command in the required format
                    string cmd = $"RESET; ${_lastSelectedClientId}:RESET#";
                    await _server.SendToClientByIdAsync(_lastSelectedClientId, cmd);
                    LogToFile($"Reset command sent to client: {_lastSelectedClientId}");
                }
                catch (Exception ex)
                {
                    LogToFile($"Error sending RESET to client {_lastSelectedClientId}: {ex.Message}");
                    MessageBox.Show($"Failed to send RESET: {ex.Message}", "Error",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private async void StartServerButton_Click(object sender, EventArgs e)
        {
            LogToFile("Start/Stop Server button clicked");
            button1.Enabled = false;

            if (!_serverConnected)
            {
                // Start the server in a background task
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _server.StartAsync();
                        _serverConnected = true;

                        // Update UI on the UI thread
                        this.Invoke((MethodInvoker)delegate
                        {
                            LogMessage("Server started successfully.");
                            sendMessageButton.Enabled = true;
                            button1.Text = "Stop Server";
                            button1.Enabled = true;
                        });
                    }
                    catch (Exception ex)
                    {
                        LogMessage($"Error starting server: {ex.Message}");
                        button1.Enabled = true;
                    }
                });
            }
            else
            {
                // Stop the server in a background task
                await Task.Run(() =>
                {
                    try
                    {
                        _server.Stop();
                        _serverConnected = false;

                        // Update UI on the UI thread
                        this.Invoke((MethodInvoker)delegate
                        {
                            LogMessage("Server stopped.");
                            sendMessageButton.Enabled = false;
                            if (localNetworkLabel != null) localNetworkLabel.Text = "N/A";
                            if (lanNetworkLabel != null) lanNetworkLabel.Text = "N/A";
                            button1.Text = "Start Server";
                            button1.Enabled = true;
                        });
                    }
                    catch (Exception ex)
                    {
                        LogMessage($"Error stopping server: {ex.Message}");
                        button1.Enabled = true;
                    }
                });
            }
        }

        private async void SendMessageButton_Click(object sender, EventArgs e)
        {
            LogToFile("Send Message button clicked");
            if (!_serverConnected)
            {
                MessageBox.Show("Server is not running. Please start the server first.", "Error",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // Disable the button while sending to prevent multiple clicks
            sendMessageButton.Enabled = false;
            try
            {
                await ShowSendMessageDialog();
            }
            finally
            {
                sendMessageButton.Enabled = true;
            }
        }

        // Method to show the send message dialog
        private async Task ShowSendMessageDialog()
        {
            LogToFile("Preparing to show send message dialog");
            await Task.Run(() =>
            {
                using (var inputDialog = new Form())
                {
                    inputDialog.Text = "Send Message to Client(s)";
                    inputDialog.Width = 400;
                    inputDialog.Height = 200;
                    inputDialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                    inputDialog.MaximizeBox = false;
                    inputDialog.MinimizeBox = false;
                    inputDialog.StartPosition = FormStartPosition.CenterParent;

                    var messageLabel = new Label()
                    {
                        Text = "Enter message to send to all connected clients:",
                        Left = 20,
                        Top = 20,
                        AutoSize = true
                    };

                    var messageBox = new TextBox()
                    {
                        Left = 20,
                        Top = 50,
                        Width = 350,
                        Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                        Multiline = true,
                        Height = 60
                    };

                    var sendButton = new Button()
                    {
                        Text = "Send",
                        Left = 295,
                        Top = 120,
                        Width = 75,
                        Anchor = AnchorStyles.Bottom | AnchorStyles.Right
                    };

                    var cancelButton = new Button()
                    {
                        Text = "Cancel",
                        Left = 210,
                        Top = 120,
                        Width = 75,
                        Anchor = AnchorStyles.Bottom | AnchorStyles.Right
                    };

                    sendButton.Click += async (s, args) =>
                    {
                        if (!string.IsNullOrWhiteSpace(messageBox.Text))
                        {
                            try
                            {
                                string messageToSend = $"[Server] {messageBox.Text}";
                                await _server.SendToClientAsync(messageToSend);
                                LogMessage($"Sent to client(s): {messageToSend}");
                                LogToFile($"Message sent to all connected clients. Length: {messageToSend.Length} chars");
                                inputDialog.DialogResult = DialogResult.OK;
                                inputDialog.Close();
                            }
                            catch (Exception ex)
                            {
                                LogMessage($"[Error] Failed to send message: {ex.Message}");
                            }
                        }
                        else
                        {
                            MessageBox.Show("Please enter a message to send.", "Error",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                    };

                    cancelButton.Click += (s, args) =>
                    {
                        inputDialog.DialogResult = DialogResult.Cancel;
                        inputDialog.Close();
                    };

                    inputDialog.Controls.Add(messageLabel);
                    inputDialog.Controls.Add(messageBox);
                    inputDialog.Controls.Add(sendButton);
                    inputDialog.Controls.Add(cancelButton);
                    inputDialog.AcceptButton = sendButton;
                    inputDialog.CancelButton = cancelButton;
                    inputDialog.ShowDialog(this);

                }
            });
        }

        static string GetDeviceLocalIp()
        {
            IPHostEntry entry = Dns.GetHostEntry(Dns.GetHostName());
            List<string> ips = (from ip in entry.AddressList
                                where ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                                select ip.ToString()).ToList();
            return ips[0];
        }

        private async void SendButton_Click(object sender, EventArgs e)
        {
            using (var inputDialog = new Form())
            {
                inputDialog.Text = "Send Message";
                inputDialog.Width = 300;
                inputDialog.Height = 150;
                inputDialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                inputDialog.MaximizeBox = false;
                inputDialog.MinimizeBox = false;
                inputDialog.StartPosition = FormStartPosition.CenterParent;

                var messageBox = new TextBox()
                {
                    Left = 20,
                    Top = 20,
                    Width = 240,
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
                };

                var sendButton = new Button()
                {
                    Text = "Send",
                    Left = 185,
                    Top = 60,
                    Width = 75,
                    Anchor = AnchorStyles.Top | AnchorStyles.Right
                };

                sendButton.Click += async (s, args) =>
                {
                    if (!string.IsNullOrWhiteSpace(messageBox.Text))
                    {
                        await Task.Run(async () =>
                        {
                            await _server.SendToClientAsync(messageBox.Text);
                        });
                        LogMessage($"[Server] {messageBox.Text}");
                        inputDialog.DialogResult = DialogResult.OK;
                    }
                };

                inputDialog.Controls.Add(messageBox);
                inputDialog.Controls.Add(sendButton);
                inputDialog.AcceptButton = sendButton;

                await Task.Run(() => inputDialog.ShowDialog(this));
            }
        }

        private void Label5_Click(object sender, EventArgs e) { }
        private void Label6_Click(object sender, EventArgs e) { }
        private void Label7_Click(object sender, EventArgs e) { }

        private void Button4_Click(object sender, EventArgs e)
        {
            LogToFile("Client Status button clicked");
            try
            {

            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [ERROR] Failed to open Client_status form: {ex}");
            }
        }

        private async void Button3_Click(object sender, EventArgs e)
        {
            Debug.WriteLine($"[DEBUG] Reset button clicked. _lastSelectedClientId: {_lastSelectedClientId}");

            if (string.IsNullOrWhiteSpace(_lastSelectedClientId))
            {
                Debug.WriteLine("[DEBUG] No client selected or _lastSelectedClientId is empty");
                MessageBox.Show("Select a client first.", "Reset", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                // Display known client IDs for debugging
                var knownClientIds = _server.GetKnownClientIds();
                Debug.WriteLine($"[DEBUG] Known client IDs: {string.Join(", ", knownClientIds)}");

                // Ensure the selected client is connected/known
                if (!knownClientIds.Contains(_lastSelectedClientId))
                {
                    Debug.WriteLine($"[DEBUG] Selected client ID '{_lastSelectedClientId}' is not connected.");
                    MessageBox.Show("Selected client is not connected.", "Reset", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                Debug.WriteLine($"[DEBUG] Attempting to send $RESET# to client: {_lastSelectedClientId}");

                // Send the $RESET# reset/acknowledgement command
                await _server.SendToClientByIdAsync(_lastSelectedClientId, "$RESET#");

                Debug.WriteLine($"[DEBUG] Sent $RESET# to client: {_lastSelectedClientId}");
                MessageBox.Show($"Sent $RESET# to client {_lastSelectedClientId}.", "Reset", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [ERROR] Failed to send $RESET#: {ex}");
                MessageBox.Show("Failed to send $RESET# to the client.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async void Form1_Load(object sender, EventArgs e)
        {
            try
            {
                await Task.Run(() =>
                {
                    LogToFile("Form1 loaded and initializing components");
                    LogToFile($"Application version: {Application.ProductVersion}");
                    LogToFile($"OS Version: {Environment.OSVersion}");
                });

                // If the button exists in the designer, hide it
                if (Controls.Find("btnExportToExcel", true).FirstOrDefault() is Button btnExportToExcel)
                {
                    btnExportToExcel.Enabled = false;
                    btnExportToExcel.Visible = false;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error in Form1_Load: {ex.Message}");
            }
        }

        private void ExportToExcel_Click(object sender, EventArgs e)
        {
            LogToFile("Exporting data to Excel");
            try
            {
                if (_workbook != null)
                {
                    try
                    {
                        _workbook.Save();
                    }
                    catch (Exception ex)
                    {
                        LogToFile($"ExportToExcel: Save failed: {ex.Message}");
                    }
                    Process.Start(_excelFilePath);
                }
                else
                {
                    Process.Start(_excelFilePath);
                }
            }
            catch (Exception ex)
            {
                LogToFile($"Error exporting to Excel: {ex.Message}");
                MessageBox.Show($"Error exporting to Excel: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                // Do not aggressively close the global Excel instance here if user opened it
                // We release local worksheet/workbook references only if they exist
                if (_worksheet != null)
                {
                    try { Marshal.ReleaseComObject(_worksheet); } catch { }
                    _worksheet = null;
                }

                if (_workbook != null)
                {
                    try
                    {
                        _workbook.Close(false);
                        Marshal.ReleaseComObject(_workbook);
                    }
                    catch (Exception ex)
                    {
                        LogToFile($"Error closing workbook in ExportToExcel_Click: {ex.Message}");
                    }
                    _workbook = null;
                }

                if (_excelApp != null)
                {
                    try
                    {
                        _excelApp.Quit();
                        Marshal.ReleaseComObject(_excelApp);
                    }
                    catch (Exception ex)
                    {
                        LogToFile($"Error quitting Excel in ExportToExcel_Click: {ex.Message}");
                    }
                    _excelApp = null;
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        private Task ExportToExcelAsync()
        {
            if (_disposed)
                return Task.CompletedTask;

            return UpdateExcelWithCurrentStatusAsync();
        }

        private void comboBox1_SelectedIndexChanged_1(object sender, EventArgs e)
        {
            // If designer is wired to this handler instead, you can forward it:
            // ComboBox1_SelectedIndexChanged(sender, e);
        }
    }
}
