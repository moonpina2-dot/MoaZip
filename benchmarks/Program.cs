using MoaZip.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

// Windows x64. Build with dotnet build benchmarks -c Release.
// Both contenders run as separate processes, without GUI, on the same local disk.
// Input generation and full validation happen outside timed regions.
internal static class Program
{
    static void Main(string[] args)
    {
        if (args.Length == 1 && args[0].EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            Archives.Pack(new[] { "corpus" }, args[0], PackLevel.Normal, null, null, default);
            return;
        }
        string bz = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Bandizip", "bz.exe");
        if (!File.Exists(bz)) throw new FileNotFoundException("Bandizip bz.exe was not found.", bz);
        string temp = Path.Combine(Path.GetTempPath(), "MoaZip-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = temp;
            Console.WriteLine($"Bandizip {FileVersionInfo.GetVersionInfo(bz).FileVersion}");
            string self = typeof(Program).Assembly.Location;
            var data = Generate();
            Console.WriteLine($"Source: {data.Count} files, {data.Values.Sum(bytes => bytes.Length)} bytes");
            var moa = new List<double>();
            var bandi = new List<double>();
            bool reverse = args.Contains("--bandi-first");
            for (int i = 0; i <= 3; i++)
            {
                bool moaFirst = i % 2 == 0 ^ reverse;
                if (moaFirst) Run("moa", self, "{0}", moa);
                Run("bandi", bz, "c -fmt:zip -l:5 {0} corpus", bandi);
                if (!moaFirst) Run("moa", self, "{0}", moa);

                void Run(string label, string executable, string argsTemplate, List<double> times)
                {
                    string output = $"{label}-{i}.zip";
                    var start = new ProcessStartInfo(executable, string.Format(argsTemplate, output))
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
                    };
                    var clock = Stopwatch.StartNew();
                    using var child = Process.Start(start)!;
                    child.StandardOutput.BaseStream.CopyTo(Stream.Null);
                    child.WaitForExit();
                    clock.Stop();
                    if (child.ExitCode != 0) throw new IOException($"Process {label} returned {child.ExitCode}");
                    if (i > 0) times.Add(clock.Elapsed.TotalMilliseconds);
                    Validate(output, data);
                    Console.WriteLine($"{label} pass {i} ({(i == 0 ? "warmup" : "timed")}): {clock.Elapsed.TotalMilliseconds:F2} ms, {new FileInfo(output).Length} bytes, verified");
                }
            }
            moa.Sort();
            bandi.Sort();
            Console.WriteLine($"Median wall time including process startup: MoaZip {moa[1]:F2} ms, bz.exe {bandi[1]:F2} ms");
        }
        finally
        {
            Environment.CurrentDirectory = cwd;
            Directory.Delete(temp, true);
        }
    }

    private static Dictionary<string, byte[]> Generate()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var data = new Dictionary<string, byte[]>();
        var random = new Random(42);
        for (int i = 0; i < 1000; i++)
        {
            var lines = new StringBuilder();
            for (int j = 0; j < 128; j++)
                lines.Append($"{{\"event\":{j},\"id\":{i},\"type\":\"measurement\",\"value\":{random.Next()},\"station\":{i % 20}}}\n");
            data.Add($"corpus/group-{i % 20}/data-{i}.jsonl", Encoding.UTF8.GetBytes(lines.ToString()));
        }
        for (int i = 0; i < 4; i++)
        {
            var bytes = new byte[1024 * 1024];
            random.NextBytes(bytes);
            data.Add($"corpus/media-{i}.bin", bytes);
        }
        foreach (var pair in data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(pair.Key)!);
            File.WriteAllBytes(pair.Key, pair.Value);
        }
        return data;
    }

    private static void Validate(string path, Dictionary<string, byte[]> data)
    {
        var seen = new HashSet<string>();
        using var zip = new ZipArchive(File.OpenRead(path), ZipArchiveMode.Read);
        foreach (var item in zip.Entries.Where(entry => entry.Name.Length != 0))
        {
            string name = item.FullName.Replace('\\', '/');
            using var contents = item.Open();
            using var buffer = new MemoryStream();
            contents.CopyTo(buffer);
            if (!seen.Add(name) || !data.TryGetValue(name, out byte[] source) || !source.SequenceEqual(buffer.ToArray()))
                throw new InvalidDataException("Mismatch " + name);
        }
        if (seen.Count != data.Count) throw new InvalidDataException($"Missing files in {path} ({seen.Count}/{data.Count})");
    }
}
