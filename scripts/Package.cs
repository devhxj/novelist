#:property PublishAot=false

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

if (args.Length != 1 || !Regex.IsMatch(args[0], @"\A[0-9]+\.[0-9]+\.[0-9]+(-[0-9a-zA-Z-]+(\.[0-9a-zA-Z-]+)*)?\z"))
{
    Console.Error.WriteLine("Usage: dotnet run --file scripts/Package.cs -- 1.2.3");
    return 2;
}
if (!OperatingSystem.IsWindows() || !File.Exists("Novelist.slnx"))
    throw new InvalidOperationException("Run from the Novelist repository root on Windows.");

var version = args[0];
var root = Environment.CurrentDirectory;
var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
var x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
var bash = Tool("GIT_BASH", Path.Combine(programs, "Git/bin/bash.exe"));
var zip = Tool("SEVEN_ZIP", Path.Combine(programs, "7-Zip/7z.exe"), "7z.exe");
var iscc = Tool("ISCC_PATH", Path.Combine(x86, "Inno Setup 6/ISCC.exe"),
    Path.Combine(programs, "Inno Setup 6/ISCC.exe"), Path.Combine(root, "build/runtime/tools/inno/ISCC.exe"), "ISCC.exe");
var work = Directory.CreateDirectory(Path.GetFullPath($"build/tmp/package-{Guid.NewGuid():N}"));
var publish = Path.Combine(work.FullName, "publish");
var output = Directory.CreateDirectory(Path.Combine(work.FullName, "out")).FullName;
var dist = Path.GetFullPath($"build/dist/v{version}");

try
{
    // 所有安装文件与压缩包来自同一次发布，不复用已有的 build/bin。
    Environment.SetEnvironmentVariable("VERSION", version);
    Environment.SetEnvironmentVariable("CONFIGURATION", "Release");
    Environment.SetEnvironmentVariable("NATIVE_AOT", "1");
    Environment.SetEnvironmentVariable("BUNDLE_BGE_SMALL", "1");
    Environment.SetEnvironmentVariable("PUBLISH_DIR", Path.GetRelativePath(root, publish).Replace('\\', '/'));
    Run(bash, root, "scripts/novelist-publish.sh", "win-x64");
    var exe = Path.Combine(publish, "novelist.exe");
    var actual = FileVersionInfo.GetVersionInfo(exe).ProductVersion;
    if (actual?.Split('+')[0] != version)
        throw new InvalidDataException($"Expected {version}, got {actual}.");
    Console.WriteLine($"NativeAOT {actual}");

    var files = Inventory(publish);
    foreach (var name in new[] { "novelist.exe", "LICENSE", "NOTICE", "e_sqlite3.dll", "vec0.dll",
        "onnxruntime.dll", "runtime/models/model.onnx", "runtime/models/vocab.txt", "runtime/models/bge-small-LICENSE.txt" })
        if (!files.ContainsKey(name)) throw new FileNotFoundException(name);
    if (!files.Keys.Any(f => f.StartsWith("git2-") && f.EndsWith(".dll")) ||
        files.ContainsKey("Novelist.App.dll") || files.ContainsKey("coreclr.dll"))
        throw new InvalidDataException("Expected NativeAOT binaries with libgit2.");

    // 各分包互不重叠，保留模型和运行库的相对路径。
    string[] parts = ["core", "onnx-runtime", "bge-small-zh"];
    string Archive(string part) => Path.Combine(output, $"novelist-win-x64-aot-{part}.7z");
    foreach (var part in parts)
    {
        var members = files.Keys.Where(f => Part(f) == part).ToArray();
        Run(zip, publish, ["a", "-mx=9", "-ms=on", Archive(part), .. members]);
    }
    Run(zip, publish, "a", "-mx=9", "-ms=on", Archive("full"), "*");

    var restored = Path.Combine(work.FullName, "restored");
    var full = Path.Combine(work.FullName, "full");
    foreach (var part in parts)
    {
        Run(zip, root, "x", "-aos", $"-o{restored}", Archive(part));
        if (part == "core") Smoke(restored);
    }
    Check(restored);
    Run(zip, root, "x", $"-o{full}", Archive("full"));
    Check(full);

    Run(iscc, root, "/Q", $"/O{output}", $"/DPublishDir={publish}", "build/package/windows/setup.iss");
    if (!File.Exists(Path.Combine(output, $"novelist-v{version}-windows-amd64.exe")))
        throw new InvalidDataException("Missing installer.");

    // 验证通过后才交付本次生成的文件，校验清单不扫描历史产物。
    File.WriteAllText(Path.Combine(output, "sha256sums.txt"),
        string.Concat(Inventory(output).Select(pair => $"{pair.Value}  {pair.Key}\n")));
    Directory.CreateDirectory(dist);
    foreach (var file in Directory.GetFiles(output))
        File.Move(file, Path.Combine(dist, Path.GetFileName(file)), true);
    Console.WriteLine($"Verified packages: {dist}");

    void Check(string directory)
    {
        if (!files.SequenceEqual(Inventory(directory)))
            throw new InvalidDataException($"Extracted content differs from publish: {directory}");
        Smoke(directory);
    }
}
finally
{
    // 只清理本次创建的暂存目录。
    if (work.Parent?.FullName == Path.GetFullPath("build/tmp") && work.Name.StartsWith("package-"))
        work.Delete(true);
}
return 0;

static string Part(string file) =>
    file.StartsWith("runtime/models/") ? "bge-small-zh" :
    file.StartsWith("runtime/onnx/") || (file.StartsWith("onnxruntime") && file.EndsWith(".dll"))
        ? "onnx-runtime" : "core";

static SortedDictionary<string, string> Inventory(string directory)
{
    var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
    foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
    {
        using var stream = File.OpenRead(file);
        result.Add(Path.GetRelativePath(directory, file).Replace('\\', '/'), Convert.ToHexStringLower(SHA256.HashData(stream)));
    }
    return result;
}

static string Tool(string variable, params string[] candidates) =>
    Environment.GetEnvironmentVariable(variable) ?? candidates.FirstOrDefault(File.Exists) ?? candidates[^1];

static void Smoke(string directory)
{
    Console.WriteLine($"Checking {directory}");
    Run(Path.Combine(directory, "novelist.exe"), directory, "--smoke-test", "--software");
}

static void Run(string file, string directory, params string[] arguments)
{
    var info = new ProcessStartInfo(file)
    {
        WorkingDirectory = directory,
        UseShellExecute = false,
        CreateNoWindow = true,
        WindowStyle = ProcessWindowStyle.Hidden
    };
    foreach (var arg in arguments) info.ArgumentList.Add(arg);
    using var process = Process.Start(info) ?? throw new InvalidOperationException($"Cannot start {file}.");
    if (!process.WaitForExit(arguments.Contains("--smoke-test") ? 90_000 : Timeout.Infinite))
    {
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
        throw new TimeoutException($"Smoke test timed out: {file}");
    }
    if (process.ExitCode != 0) throw new InvalidOperationException($"{file} exited with {process.ExitCode}.");
}
