using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using MoaZip.Core;

namespace MoaZip.CommandLine;

internal static class Commands
{
    private const string Usage = """
        모아집 1.4.0   MoaZip.exe

          MoaZip.exe a [옵션] 결과.7z 파일이나폴더 ...    새 압축 파일 만들기
          MoaZip.exe x 압축파일 [-o폴더] [-p]           새 폴더에 압축 풀기
          MoaZip.exe l 압축파일 [-p]                    목록 보기
          MoaZip.exe t 압축파일 [-p]                    무결성 검사

          --turbo     7Z 또는 MOA 기본 고속 모드
          -mx=0       저장만     -mx=1   빠르게     -mx=5   보통     -mx=9   최대
          -v10m       10 MiB씩 분할하기 (b, k, m, g 단위). EGG는 .vol1.egg부터 시작합니다.
          --z01       -v와 함께 표준 분할 ZIP 만들기 (.z01, .z02, …, .zip)
          --encoding=932  파일 이름의 문자 코드 지정 (예 949 한국어, 932 일본어)
          --encoding=repair  UTF-8을 잘못 해석한 뒤 다시 저장한 파일 이름 복원
          -o폴더      압축 풀 위치. 생략하면 현재 폴더에서 시작합니다.
          -p          암호를 대화식으로 입력합니다. 명령줄에는 암호를 적지 마세요.
          --          뒤에 오는 인수를 모두 파일이나 폴더 이름으로 처리합니다.

        ZIP과 EGG는 기본으로 -mx=5를 사용합니다. 7Z에 암호를 설정하면 기본값이 -mx=5로 바뀝니다.
        기존 파일은 덮어쓰지 않습니다. 작업을 취소하려면 Ctrl+C를 누르세요.
        """;

    private sealed class UsageError(string message) : Exception(message);

    internal static int Run(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h" or "-?" or "/?")
        {
            Console.WriteLine(Usage);
            return 0;
        }
        if (args[0] == "--version") { Console.WriteLine("MoaZip.exe 1.4.0"); return 0; }

        using var stop = new CancellationTokenSource();
        void Cancel(object sender, ConsoleCancelEventArgs e) { e.Cancel = true; stop.Cancel(); }
        Console.CancelKeyPress += Cancel;
        try
        {
            Execute(args, stop.Token);
            return 0;
        }
        catch (UsageError ex)
        {
            Console.Error.WriteLine(ex.Message + " 사용법은 MoaZip.exe --help로 확인하세요.");
            return 7;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("작업을 취소했습니다.");
            return 255;
        }
        catch (PasswordRequiredException ex)
        {
            Console.Error.WriteLine(ex.Message + " -p 옵션으로 암호를 입력하세요.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("작업 실패  " + ex.Message);
        }
        finally { Console.CancelKeyPress -= Cancel; }
        return 2;
    }

    private static void Execute(string[] args, CancellationToken token)
    {
        string command = args[0].ToLowerInvariant();
        if (command is not ("a" or "x" or "l" or "t"))
            throw new UsageError("명령은 a, x, l, t 중에서 선택하세요.");
        var paths = new List<string>();
        string? output = null;
        PackLevel? level = null;
        long volume = 0;
        int codePage = 0;
        bool password = false, literal = false, zipParts = false;
        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (literal || !arg.StartsWith("-", StringComparison.Ordinal)) { paths.Add(arg); continue; }
            string option = arg.ToLowerInvariant();
            if (command != "a" && option.StartsWith("--encoding=", StringComparison.Ordinal))
            {
                if (codePage == 0 && option == "--encoding=repair")
                {
                    codePage = ArchiveText.RepairUtf8;
                    continue;
                }
                if (codePage != 0 || !int.TryParse(option.Substring(11), NumberStyles.None, CultureInfo.InvariantCulture, out codePage)
                    || !ArchiveText.IsNameCodePage(codePage)) throw new UsageError("파일 이름의 문자 코드를 확인하세요. 예) --encoding=949");
                continue;
            }
            if (option == "--") { literal = true; continue; }
            if (option == "-p") { password = true; continue; }
            if (option.StartsWith("-p", StringComparison.Ordinal))
                throw new UsageError("암호를 명령줄에 적지 말고 -p만 지정하세요.");
            if (option.StartsWith("-o", StringComparison.Ordinal))
            {
                if (command != "x" || output != null) throw new UsageError("-o는 압축을 풀 때 한 번만 지정하세요.");
                if (arg.Length > 2) output = arg.Substring(arg[2] == '=' ? 3 : 2);
                else if (++i < args.Length && !args[i].StartsWith("-", StringComparison.Ordinal)) output = args[i];
                if (string.IsNullOrWhiteSpace(output)) throw new UsageError("-o 뒤에 대상 폴더를 지정하세요.");
                continue;
            }
            if (command == "a" && option.StartsWith("-v", StringComparison.Ordinal))
            {
                if (volume != 0) throw new UsageError("분할 크기는 한 번만 지정하세요.");
                volume = VolumeSize(option.Substring(2));
                continue;
            }
            if (command == "a" && option == "--z01") { zipParts = true; continue; }
            if (command != "a") throw new UsageError("이 명령에 사용할 수 없는 옵션입니다.");
            if (level != null) throw new UsageError("압축 수준은 한 번만 지정하세요.");
            level = option switch
            {
                "--turbo" => PackLevel.Turbo, "-mx=0" => PackLevel.Store, "-mx=1" => PackLevel.Fast,
                "-mx=5" => PackLevel.Normal, "-mx=9" => PackLevel.Maximum,
                _ => throw new UsageError("압축 옵션을 확인하세요.")
            };
        }

        if (paths.Count == 0 || string.IsNullOrWhiteSpace(paths[0]))
            throw new UsageError("압축 파일 경로를 지정하세요.");
        string archive = paths[0];
        paths.RemoveAt(0);
        if (command == "a")
        {
            if (paths.Count == 0) throw new UsageError("압축할 파일이나 폴더를 추가하세요.");
            string ext = Path.GetExtension(archive).ToLowerInvariant();
            if (ext is not (".zip" or ".7z" or ".moa" or ".egg")) throw new UsageError("저장할 확장자는 .zip, .7z, .moa, .egg 중에서 선택하세요.");
            if (password && ext is ".moa" or ".egg") throw new UsageError("암호가 필요하면 .7z 또는 .zip을 선택하세요.");
            level ??= ext is ".zip" or ".egg" || password ? PackLevel.Normal : PackLevel.Turbo;
            if (level == PackLevel.Turbo && (ext is ".zip" or ".egg" || password))
                throw new UsageError("ZIP, EGG 또는 암호 압축에는 --turbo를 사용할 수 없습니다.");
        }
        else if (paths.Count != 0) throw new UsageError("압축 파일 하나를 지정하세요.");

        string? secret = null;
        if (password)
        {
            secret = Prompt("암호", token);
            if (command == "a" && secret != Prompt("암호 확인", token)) throw new UsageError("입력한 두 암호가 다릅니다.");
        }

        if (command == "l")
        {
            List(Archives.Open(archive, secret, token, codePage), token);
            return;
        }

        string result;
        using (var progress = new ProgressLine())
        {
            switch (command)
            {
                case "a":
                    result = Archives.Pack(paths, archive, level!.Value, secret, progress, token, volume, zipParts);
                    break;
                case "x":
                    result = Archives.Extract(archive, output ?? Environment.CurrentDirectory, null, false, secret, progress, token, false, codePage);
                    break;
                default:
                    Archives.Test(archive, secret, progress, token, codePage);
                    result = "검사 완료  " + archive;
                    break;
            }
        }
        Console.WriteLine(result);
    }

    private static long VolumeSize(string text)
    {
        int unit = text.Length == 0 ? -1 : "bkmg".IndexOf(text[text.Length - 1]);
        if (unit >= 0) text = text.Substring(0, text.Length - 1);
        long scale = 1L << (10 * Math.Max(unit, 0));
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long count) ||
            count <= 0 || count > long.MaxValue / scale)
            throw new UsageError("분할 크기는 -v10m처럼 양의 정수와 단위로 지정하세요.");
        return count * scale;
    }

    private static string Prompt(string title, CancellationToken token)
    {
        if (Console.IsInputRedirected) throw new UsageError("암호는 대화식 콘솔에서만 입력할 수 있습니다.");
        Console.Error.Write(title + " > ");
        var chars = new StringBuilder();
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!Console.KeyAvailable) { token.WaitHandle.WaitOne(30); continue; }
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException();
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace) { if (chars.Length > 0) chars.Length--; }
                else if (!char.IsControl(key.KeyChar)) chars.Append(key.KeyChar);
            }
            if (chars.Length == 0) throw new UsageError("빈 암호는 사용할 수 없습니다.");
            return chars.ToString();
        }
        finally { chars.Clear(); Console.Error.WriteLine(); }
    }

    private static void List(ArchiveInfo archive, CancellationToken token)
    {
        Console.WriteLine($"{archive.Format}    {(archive.UsesMoaEngine ? "MoaEngine" : "MoaZip")}    항목 {archive.Entries.Count}개");
        Console.WriteLine("    크기(바이트)  파일 경로");
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string size = entry.IsDirectory ? "<DIR>" : entry.SizeKnown ? entry.Size.ToString(CultureInfo.InvariantCulture) : "?";
            Console.WriteLine($"{size,16}  {entry.Path}");
        }
    }

    private sealed class ProgressLine : IProgress<JobProgress>, IDisposable
    {
        private readonly bool enabled = !Console.IsErrorRedirected && !Console.IsOutputRedirected;
        private int shown = -1;
        public void Report(JobProgress job)
        {
            if (!enabled || shown == job.Percent) return;
            shown = job.Percent;
            Console.Error.Write($"\r{shown,3}%");
        }
        public void Dispose() { if (shown >= 0) Console.Error.WriteLine(); }
    }
}
