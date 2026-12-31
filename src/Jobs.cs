using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MoaZip.Core;
using static MoaZip.Display;

namespace MoaZip;

public partial class MainWindow
{
    private void Feedback(string text, string color = "Dull", string? result = null)
    {
        Status.Text = text;
        Status.Foreground = Resource<Brush>(color);
        lastOutput = result;
        RevealButton.Visibility = VisibleWhen(result != null);
        ResultButton.Visibility = VisibleWhen(result != null && Desktop.IsArchive(result) && File.Exists(Native.ExtendedPath(result)));
    }

    private void ShowError(Exception error)
    {
        string message = error.Message;
        Feedback(message, "Error");
        MessageBox.Show(this, message, "작업을 완료할 수 없습니다", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Guard(Action action)
    {
        try { action(); } catch (Exception ex) { ShowError(ex); }
    }
    private void Stop(object sender, RoutedEventArgs e) => Cancel();
    private void Cancel()
    {
        operation?.Cancel();
        CancelButton.IsEnabled = false;
        JobDetail.Text = "작업을 취소하고 임시 파일을 정리하고 있습니다.";
    }

    private void SetProgress(string title, string detail)
    {
        JobTitle.Text = title;
        JobDetail.Text = detail;
        Bar.Value = 0;
        Bar.IsIndeterminate = true;
        Percent.Text = "";
    }

    private async Task Execute(string title, string detail, Func<CancellationToken, Task> work)
    {
        if (operation != null) return;
        using var source = new CancellationTokenSource();
        operation = source;
        SetProgress(title, detail);
        CancelButton.IsEnabled = true;
        Surface.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;
        try { await work(source.Token); }
        catch (OperationCanceledException)
        {
            Feedback("작업을 취소했습니다.");
            log.Insert(0, new JobRecord(title, "취소", detail, null));
        }
        catch (Exception ex)
        {
            log.Insert(0, new JobRecord(title + "  ·  " + detail, "실패", ex.Message, null));
            ShowError(ex);
        }
        finally
        {
            operation = null;
            Busy.Visibility = Visibility.Collapsed;
            Surface.IsEnabled = true;
            Bar.IsIndeterminate = false;
            if (page == Page.History) EmptyHistory.Visibility = VisibleWhen(log.Count == 0);
            if (closeAfterCancel) Close();
        }
    }

    private IProgress<JobProgress> Reporter(CancellationToken token) => new Progress<JobProgress>(p =>
    {
        if (operation?.Token != token || token.IsCancellationRequested) return;
        Bar.IsIndeterminate = false;
        Bar.Value = p.Percent;
        Percent.Text = $"{p.Percent}%";
        JobDetail.Text = p.Detail;
    });

    private async Task<T> ReadWithPassword<T>(string path, CancellationToken token, Func<string?, T> work, bool current = false)
    {
        string? secret = current ? archivePassword : null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                T result = await Task.Run(() =>
                {
                    if (current)
                    {
                        var file = new FileInfo(Native.ExtendedPath(path));
                        if (file.LastWriteTimeUtc != openedAt || file.Length != archiveSize)
                            throw new IOException("열어 둔 압축 파일이 변경되었습니다. 다시 열어 주세요.");
                    }
                    return work(secret);
                }, token);
                if (current) archivePassword = secret;
                return result;
            }
            catch (PasswordRequiredException ex)
            {
                secret = AskPassword(Path.GetFileName(path), false, secret == null ? "압축 파일의 암호를 입력해 주세요." : ex.Message);
                if (secret == null) throw new OperationCanceledException();
            }
        }
    }

    private int nameCodePage;

    private async void NameEncodingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing || operation != null || page != Page.Browse || archive == null ||
            NameEncoding.SelectedItem is not ComboBoxItem { Tag: int selected } || selected == nameCodePage) return;
        await Browse(archive.FilePath, selected, true);
        if (nameCodePage != selected) SelectCodePage(NameEncoding, nameCodePage);
    }

    private Task Browse(string path, int codePage = 0, bool changingEncoding = false) => Execute("압축 파일 여는 중", Path.GetFileName(path), async token =>
    {
        var file = new FileInfo(Native.ExtendedPath(path));
        DateTime modified = file.LastWriteTimeUtc;
        long size = file.Length;
        var opened = await ReadWithPassword(path, token, password =>
        {
            var info = Archives.Open(path, password, token, codePage);
            var rows = info.Entries.Where(entry => entry.Path != ".").Select(entry => new FileRow(entry)).ToList();
            return (info, rows, password);
        }, changingEncoding);
        nameCodePage = codePage;
        archive = opened.info;
        archivePassword = opened.password;
        openedAt = modified;
        archiveSize = size;
        members = opened.rows;
        unpackedText = archive.Entries.All(x => x.SizeKnown || x.IsDirectory) ? HumanSize(archive.UnpackedSize) : "크기 알 수 없음";
        if (!changingEncoding) browseTarget = Path.GetDirectoryName(path)!;
        Navigate(Page.Browse);
        Feedback("항목을 선택하면 필요한 파일만 풀 수 있습니다.");
    });

    private async void Preview(object sender, RoutedEventArgs e)
    {
        if (archive == null || Files.SelectedItem is not FileRow item || !item.Previewable) return;
        string path = archive.FilePath;
        bool image = ImageFile(item.Extension);
        int limit = image ? 16 * 1024 * 1024 : 1024 * 1024;
        await Execute("미리 보기", item.Name, async token =>
        {
            if (item.Bytes > limit) throw new IOException($"미리 보기는 {HumanSize(limit)} 이하의 파일을 지원합니다.");
            var data = await ReadWithPassword(path, token, p => Archives.Preview(path, item.Member!.Index, p, limit, token, nameCodePage), true);
            DisplayPreview(item.Name, data, image);
        });
    }

    private static string ValidatePath(string input)
    {
        string path = input.Trim();
        if (path.Length == 0 || !Path.IsPathRooted(path) || Path.GetPathRoot(path)!.Length < 3)
            throw new IOException("저장 위치를 전체 경로로 입력해 주세요.");
        return Path.GetFullPath(path);
    }
    private async void RunJob(object sender, RoutedEventArgs e)
    {
        if (operation != null || Items.Count == 0) return;
        try
        {
            if (page == Page.Pack) await Compress();
            else if (page == Page.Batch) await BatchJob(Files.Items.Cast<FileRow>().Select(x => x.FullName).ToArray(), false);
            else if (page == Page.Browse) await ExtractCurrent();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private Task Compress()
    {
        string dest = ValidatePath(packTarget);
        if (!dest.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            string old = Path.GetExtension(dest).ToLowerInvariant();
            Destination.Text = dest = old is ".7z" or ".zip" or ".moa" or ".egg" ? Path.ChangeExtension(dest, Extension) : dest + Extension;
        }
        string[] sources = packFiles.Select(x => x.FullName).ToArray();
        var level = (PackLevel)Level.SelectedIndex;
        long split = Convert.ToInt64(((ComboBoxItem)Volumes.SelectedItem).Tag) * 1024 * 1024;
        string? password = null;
        bool zipParts = split > 0 && Extension == ".zip" && ZipVolumeStyle.SelectedIndex == 0;
        if (Encrypt.IsChecked == true)
        {
            password = AskPassword(Path.GetFileName(dest), true, Extension == ".zip"
                ? "ZIP은 영문, 숫자, 일반 기호로 설정합니다. 파일 이름은 보입니다."
                : "7Z는 한글 암호를 지원하며 파일 이름도 암호화합니다.");
            if (password == null) return Task.CompletedTask;
        }
        return Execute("압축 중", Path.GetFileName(dest), async token =>
        {
            var reporter = Reporter(token);
            string result = await Task.Run(() => Archives.Pack(sources, dest, level, password, reporter, token, split, zipParts), token);
            Completed("압축", result, result);
            Destination.Text = AvailableName(Path.Combine(Path.GetDirectoryName(dest)!, Path.GetFileNameWithoutExtension(dest)), Extension);
        });
    }

    private int[]? SelectedIndexes()
    {
        if (searchDelay.IsEnabled) Filter();
        if (Files.SelectedItems.Count == 0 && string.IsNullOrWhiteSpace(Query.Text)) return null;
        var selected = (Files.SelectedItems.Count == 0 ? Files.Items.Cast<FileRow>() : Files.SelectedItems.Cast<FileRow>()).ToArray();
        var indexes = new HashSet<int>(selected.Select(x => x.Member!.Index));
        var dirs = new HashSet<string>(selected.Where(x => x.DirectoryItem).Select(x => x.FullName), StringComparer.Ordinal);
        if (dirs.Count > 0)
        {
            foreach (var row in members)
            {
                var path = row.FullName;
                for (int i = path.IndexOf('\\'); i >= 0; i = path.IndexOf('\\', i + 1))
                {
                    if (!dirs.Contains(path.Substring(0, i))) continue;
                    indexes.Add(row.Member!.Index);
                    break;
                }
            }
        }
        return indexes.ToArray();
    }

    private Task ExtractCurrent()
    {
        string path = archive!.FilePath;
        string folder = ValidatePath(browseTarget);
        bool smart = Smart.IsChecked == true;
        bool tar = UnpackTar.IsChecked == true;
        int[]? indexes = SelectedIndexes();
        return Execute("압축 푸는 중", Path.GetFileName(path), async token =>
        {
            var reporter = Reporter(token);
            string result = await ReadWithPassword(path, token, p => Archives.Extract(path, folder, indexes, smart, p, reporter, token, tar, nameCodePage), true);
            Completed("압축 풀기", path, result);
        });
    }

    private void Completed(string action, string path, string result)
    {
        log.Insert(0, new JobRecord(action + "  ·  " + Path.GetFileName(path), "완료", result, result));
        Feedback($"{action} 완료    {result}", "Good", result);
    }

    private async void ChooseTest(object sender, RoutedEventArgs e)
    {
        var files = GroupVolumes(PickFiles(true, "무결성 검사"));
        if (files.Length != 0) await BatchJob(files, true);
    }
    private async void TestCurrent(object sender, RoutedEventArgs e)
    {
        if (archive != null) await BatchJob(new[] { archive.FilePath }, true);
    }

    private Task BatchJob(string[] paths, bool test)
    {
        string folder = test ? "" : ValidatePath(batchTarget);
        bool smart = Smart.IsChecked == true;
        bool tar = UnpackTar.IsChecked == true;
        string title = test ? "무결성 검사" : "압축 풀기";
        return Execute(title, Path.GetFileName(paths[0]), async token =>
        {
            int failures = 0;
            for (int i = 0; i < paths.Length; ++i)
            {
                token.ThrowIfCancellationRequested();
                string path = paths[i];
                string label = Path.GetFileName(path);
                SetProgress($"{title}   {i + 1} / {paths.Length}", label);
                var reporter = Reporter(token);
                try
                {
                    bool viewing = test && page == Page.Browse && path == archive?.FilePath;
                    int codePage = viewing ? nameCodePage : 0;
                    var result = await ReadWithPassword(path, token, password =>
                    {
                        if (!test) return Archives.Extract(path, folder, null, smart, password, reporter, token, tar);
                        Archives.Test(path, password, reporter, token, codePage);
                        return path;
                    }, viewing);
                    if (test)
                    {
                        string message = "검사 완료    " + label + "에서 손상이 발견되지 않았습니다.";
                        log.Insert(0, new JobRecord(title + "  ·  " + label, "완료", "손상 없음", path));
                        Feedback(message, "Good");
                    }
                    else Completed(title, path, result);
                }
                catch (Exception ex) when (paths.Length > 1 && !token.IsCancellationRequested)
                {
                    bool skipped = ex is OperationCanceledException;
                    failures++;
                    log.Insert(0, new JobRecord(title + "  ·  " + label, skipped ? "건너뜀" : "실패", skipped ? "암호 입력 취소" : ex.Message, null));
                }
            }
            if (paths.Length > 1)
            {
                Navigate(Page.History);
                Feedback($"{title}    {paths.Length - failures}개 완료    ·    {failures}개 실패 또는 건너뜀", failures == 0 ? "Good" : "Error");
            }
        });
    }

    private void EraseLog(object sender, RoutedEventArgs e) { log.Clear(); Navigate(Page.History); }
    private void RevealRecord(object sender, RoutedEventArgs e) => Guard(() => Desktop.Reveal(((JobRecord)((MoaButton)sender).DataContext).Location));
    private void RevealLast(object sender, RoutedEventArgs e) => Guard(() => Desktop.Reveal(lastOutput));
    private async void OpenResult(object sender, RoutedEventArgs e) { if (lastOutput != null) await Browse(lastOutput); }
}
