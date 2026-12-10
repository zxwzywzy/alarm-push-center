using System.Diagnostics;
using System.Text;

namespace AlarmPushCenter;

public sealed partial class MainForm
{
    private bool _tiaImportInProgress;

    private async Task ImportTiaProDiagAsync(Button trigger, bool useRunningProject)
    {
        if (_tiaImportInProgress) return;

        using var projectDialog = new OpenFileDialog
        {
            Title = "选择 TIA Portal V21 项目或归档",
            Filter = "TIA Portal V21 项目 (*.ap21;*.zap21)|*.ap21;*.zap21|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (!useRunningProject && projectDialog.ShowDialog(this) != DialogResult.OK) return;

        using var outputDialog = new SaveFileDialog
        {
            Title = "保存 ProDiag 报警总表",
            Filter = "CSV 表格 (*.csv)|*.csv",
            AddExtension = true,
            DefaultExt = "csv",
            InitialDirectory = useRunningProject ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : Path.GetDirectoryName(projectDialog.FileName),
            FileName = $"ProDiag报警总表_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            OverwritePrompt = true
        };
        if (outputDialog.ShowDialog(this) != DialogResult.OK) return;

        var helper = FindTiaCollector();
        if (helper is null)
        {
            MessageBox.Show(this, "未找到 TIA Openness 扫描器，请重新安装或更新客户端。", "无法导入", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var rule = _config.Rules[_ruleIndex];
        _tiaImportInProgress = true;
        trigger.Enabled = false;
        using var progress = new TiaImportProgressDialog();
        (string Message, string Title, MessageBoxIcon Icon) notice;
        try
        {
            progress.Show(this);
            IProgress<string> status = new Progress<string>(progress.SetStatus);
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = AppContext.BaseDirectory
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(helper);
            if (useRunningProject) start.ArgumentList.Add("-Running");
            else
            {
                start.ArgumentList.Add("-Project");
                start.ArgumentList.Add(projectDialog.FileName);
            }
            start.ArgumentList.Add("-Output");
            start.ArgumentList.Add(outputDialog.FileName);

            using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            var output = new StringBuilder();
            var errors = new StringBuilder();
            process.OutputDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data is null) return;
                output.AppendLine(eventArgs.Data);
                if (eventArgs.Data.StartsWith("PROGRESS|", StringComparison.OrdinalIgnoreCase))
                    status.Report(eventArgs.Data[9..]);
            };
            process.ErrorDataReceived += (_, eventArgs) => { if (eventArgs.Data is not null) errors.AppendLine(eventArgs.Data); };
            if (!process.Start()) throw new InvalidOperationException("TIA Openness 扫描器启动失败。");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync();
            process.WaitForExit();
            if (_closing || IsDisposed) return;

            if (process.ExitCode != 0)
            {
                var detail = errors.ToString().Trim();
                if (detail.StartsWith("ERROR|", StringComparison.OrdinalIgnoreCase)) detail = detail[6..];
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail) ? "TIA Openness 扫描失败，请确认 TIA V21 与 Openness 已安装。" : detail);
            }
            if (!File.Exists(outputDialog.FileName)) throw new InvalidOperationException("扫描完成，但没有生成报警总表。");

            var imported = ParseAlarmTextFile(outputDialog.FileName);
            var lines = output.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var result = lines.LastOrDefault(x => x.StartsWith("RESULT|", StringComparison.OrdinalIgnoreCase));
            if (result is null) throw new InvalidOperationException("TIA 扫描器未返回导出结果。请重新安装客户端后再试。");
            var resultParts = result.Split('|');
            var warnings = lines.Where(x => x.StartsWith("WARNING|", StringComparison.OrdinalIgnoreCase))
                .Select(x => x[8..]).ToList();
            var textListFiles = lines.Where(x => x.StartsWith("TEXTLIST|", StringComparison.OrdinalIgnoreCase))
                .Select(x => x[9..]).ToArray();
            if (textListFiles.Length == 0)
                textListFiles = resultParts.ElementAtOrDefault(6)?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? [];
            var parsedEntries = new List<AlarmTextListEntry>();
            foreach (var file in textListFiles)
            {
                try { parsedEntries.AddRange(ParseAlarmTextListFile(file).ToList()); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    warnings.Add($"无法读取 PLC 报警文本列表文件 {Path.GetFileName(file)}：{ex.Message}");
                }
            }
            foreach (var warning in warnings) Log(new RuntimeEvent("warning", warning));
            var warningSummary = warnings.Count == 0 ? "" : $"\n\n有 {warnings.Count} 项读取提示：{warnings[0]}\n完整详情见运行日志。";
            var textListEntries = parsedEntries
                .GroupBy(x => (x.PlcName, x.ListName, x.From, x.To))
                .Select(x => x.First()).ToList();
            if (imported.Count == 0 && textListEntries.Count == 0)
            {
                notice = ("没有读取到可导入的 ProDiag 报警或 PLC 报警文本列表。请确认项目有 ProDiag FB 或已配置 PLC 报警文本列表。" + warningSummary,
                    "TIA ProDiag 导入", warnings.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
            else
            {
                if (_ruleIndex < 0 || _ruleIndex >= _config.Rules.Count || !ReferenceEquals(_config.Rules[_ruleIndex], rule))
                    throw new InvalidOperationException($"扫描期间当前报警规则已更改。导出文件已保存到 {outputDialog.FileName}，请切回原规则后重新读取。");
                var importedTextListCount = textListEntries.Count;
                if (imported.Count > 0) MergeAlarmTexts(imported);
                if (textListEntries.Count > 0)
                {
                    // A failed PLC export must not remove previously imported entries for that PLC.
                    if (warnings.Count > 0)
                    {
                        var exportedPlcs = textListEntries.Select(x => x.PlcName).ToHashSet(StringComparer.Ordinal);
                        textListEntries.AddRange(rule.AlarmTextLists.Where(x => !exportedPlcs.Contains(x.PlcName)));
                    }
                    rule.AlarmTextLists = textListEntries;
                }
                var blockCount = resultParts.ElementAtOrDefault(2) ?? "-";
                notice = ($"已扫描 {blockCount} 个 ProDiag FB，导入 {imported.Count} 条报警文本、{importedTextListCount} 条文本列表内容。\n\n总表：{outputDialog.FileName}\n\n内容已写入当前规则，请点击“保存配置”生效。" + warningSummary,
                    warnings.Count == 0 ? "TIA ProDiag 导入完成" : "TIA ProDiag 部分导入完成",
                    warnings.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            if (_closing || IsDisposed) return;
            Log(new RuntimeEvent("error", $"TIA ProDiag 导入失败：{ex.Message}"));
            notice = (ex.Message, "TIA ProDiag 导入失败", MessageBoxIcon.Error);
        }

        finally
        {
            _tiaImportInProgress = false;
            if (!progress.IsDisposed) progress.Close();
            if (!trigger.IsDisposed) trigger.Enabled = true;
        }

        if (!_closing && !IsDisposed)
            MessageBox.Show(this, notice.Message, notice.Title, MessageBoxButtons.OK, notice.Icon);
    }

    private static IEnumerable<AlarmTextListEntry> ParseAlarmTextListFile(string path)
    {
        var lines = File.ReadAllLines(path);
        if (lines.Length == 0) throw new InvalidDataException("文件为空。");
        var headers = SplitDelimitedLine(lines[0]);
        int Column(string name) => headers.FindIndex(x => x.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        var plc = Column("PLC名称");
        var list = Column("文本列表");
        var from = Column("起始值");
        var to = Column("结束值");
        var text = Column("中文文本");
        if (plc < 0 || list < 0 || from < 0 || text < 0)
            throw new InvalidDataException("缺少 PLC 名称、文本列表、起始值或文本列。");
        string Cell(IReadOnlyList<string> row, int index) => index >= 0 && index < row.Count ? row[index].Trim() : "";
        foreach (var line in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cells = SplitDelimitedLine(line);
            var listName = Cell(cells, list);
            var entryText = Cell(cells, text);
            if (listName.Length == 0 || entryText.Length == 0) continue;
            yield return new AlarmTextListEntry
            {
                PlcName = Cell(cells, plc), ListName = listName, From = Cell(cells, from),
                To = Cell(cells, to), Text = entryText
            };
        }
    }

    private static string? FindTiaCollector()
    {
        var name = "AlarmPushCenter.TiaCollector.ps1";
        var deployed = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(deployed)) return deployed;
        var development = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "TiaOpennessImportAlarmCollector", name));
        return File.Exists(development) ? development : null;
    }
}

internal sealed class TiaImportProgressDialog : Form
{
    private readonly Label _status = new()
    {
        AutoSize = false, Dock = DockStyle.Top, Height = 70, Padding = new Padding(4, 12, 4, 0),
        Text = "正在准备 TIA Openness…", Font = new Font("Microsoft YaHei UI", 11, FontStyle.Bold),
        ForeColor = Color.FromArgb(15, 23, 42), TextAlign = ContentAlignment.MiddleLeft
    };

    public TiaImportProgressDialog()
    {
        Text = "TIA ProDiag 扫描";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ControlBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(560, 140);
        BackColor = Color.FromArgb(248, 250, 252);
        Padding = new Padding(22, 18, 22, 18);
        var bar = new ProgressBar { Dock = DockStyle.Bottom, Height = 9, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 24 };
        Controls.Add(_status);
        Controls.Add(bar);
    }

    public void SetStatus(string text)
    {
        if (IsDisposed) return;
        _status.Text = text;
    }
}
