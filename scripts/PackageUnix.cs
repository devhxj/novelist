#:property PublishAot=false

using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

if (args.Length is < 2 or > 3 || !Regex.IsMatch(args[0], @"\A[0-9]+\.[0-9]+\.[0-9]+(-[0-9a-zA-Z-]+(\.[0-9a-zA-Z-]+)*)?\z"))
{
    Console.Error.WriteLine("Usage: dotnet run --file scripts/PackageUnix.cs -- 1.2.3 linux-x64 [source-directory]");
    return 2;
}
var version = args[0];
var rid = args[1];
var host = OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "osx" : "unsupported";
var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
if (rid != $"{host}-{arch}" || rid is not ("linux-x64" or "osx-arm64"))
    throw new InvalidOperationException($"Build {rid} on its native host. Current host is {host}-{arch}.");
var tooling = Environment.CurrentDirectory;
var source = Path.GetFullPath(args.Length == 3 ? args[2] : ".");
if (!File.Exists(Path.Combine(source, "Novelist.slnx")))
    throw new DirectoryNotFoundException("Run from the repository root and select a Novelist source directory.");
var work = Directory.CreateDirectory(Path.Combine(source, "build/tmp", $"package-unix-{Guid.NewGuid():N}"));
var publish = Path.Combine(work.FullName, "publish");
var output = Directory.CreateDirectory(Path.Combine(work.FullName, "out")).FullName;
var dist = Path.Combine(source, $"build/dist/v{version}");
try
{
    Environment.SetEnvironmentVariable("VERSION", version);
    Environment.SetEnvironmentVariable("NATIVE_AOT", "0");
    Environment.SetEnvironmentVariable("BUNDLE_BGE_SMALL", "1");
    Environment.SetEnvironmentVariable("PUBLISH_DIR", publish);
    // macOS 的默认临时目录可能经过 /var 符号链接，SQLite 会将它解析为 /private/var。
    // 在构建目录下创建自检工作区，保留应用对数据库绝对路径的严格核对。
    if (OperatingSystem.IsMacOS())
        Environment.SetEnvironmentVariable("TMPDIR", work.FullName);
    Run("bash", source, Path.Combine(source, "scripts/novelist-publish.sh"), rid);
    var extension = host == "linux" ? "so" : "dylib";
    Require(publish, "novelist", "Novelist.App.dll", $"libcoreclr.{extension}", $"libonnxruntime.{extension}");
    using (var pe = new PEReader(File.OpenRead(Path.Combine(publish, "Novelist.App.dll"))))
    {
        var metadata = pe.GetMetadataReader();
        string? actual = null;
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var member = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (metadata.GetString(type.Name) != "AssemblyInformationalVersionAttribute") continue;
            var value = metadata.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() != 1) throw new InvalidDataException("Invalid version attribute.");
            actual = value.ReadSerializedString();
        }
        if (actual?.Split('+')[0] != version)
            throw new InvalidDataException($"Expected {version}, got product version {actual}.");
    }
    Smoke(publish);
    var platform = host == "linux" ? "linux-x64" : $"macos-{arch}";
    string archiveRoot;
    string archiveMember;
    if (host == "linux")
    {
        archiveRoot = work.FullName;
        archiveMember = "publish";
        Run("bash", source, Path.Combine(tooling, "build/package/linux/build-appimage.sh"), version);
        var appImage = Path.Combine(source, $"build/dist/novelist-v{version}-linux-x86_64.AppImage");
        var packaged = Directory.CreateDirectory(Path.Combine(work.FullName, "appimage")).FullName;
        Run(appImage, packaged, "--appimage-extract");
        var extracted = Path.Combine(packaged, "squashfs-root");
        Check(publish, extracted, allowExtra: true);
        Run(Path.Combine(extracted, "AppRun"), extracted, "--smoke-test", "--software");
        File.Move(appImage, Path.Combine(output, Path.GetFileName(appImage)));
    }
    else
    {
        Run("bash", source, Path.Combine(tooling, "build/package/macos/build-dmg.sh"), version);
        archiveRoot = Path.Combine(source, "build/bin");
        archiveMember = "Novelist.app";
        Smoke(Path.Combine(archiveRoot, archiveMember, "Contents/MacOS"));
        var dmg = Path.Combine(source, $"build/dist/novelist-v{version}-macos-{arch}.dmg");
        var mount = Directory.CreateDirectory(Path.Combine(work.FullName, "mounted")).FullName;
        Run("hdiutil", source, "attach", "-readonly", "-nobrowse", "-mountpoint", mount, dmg);
        try
        {
            var mountedApp = Path.Combine(mount, "Novelist.app");
            Run("codesign", source, "--verify", "--deep", "--strict", mountedApp);
            Check(Path.Combine(archiveRoot, archiveMember), mountedApp);
            Smoke(Path.Combine(mountedApp, "Contents/MacOS"));
        }
        finally { Run("hdiutil", source, "detach", mount); }
        File.Move(dmg, Path.Combine(output, Path.GetFileName(dmg)));
    }
    var archive = Path.Combine(output, $"novelist-v{version}-{platform}.tar.gz");
    Run("tar", archiveRoot, "-czf", archive, archiveMember);
    var restored = Directory.CreateDirectory(Path.Combine(work.FullName, "restored")).FullName;
    Run("tar", restored, "-xzf", archive);
    var restoredRoot = Path.Combine(restored, archiveMember);
    Check(Path.Combine(archiveRoot, archiveMember), restoredRoot);
    if (host == "osx") Run("codesign", source, "--verify", "--deep", "--strict", restoredRoot);
    Smoke(host == "linux" ? restoredRoot : Path.Combine(restoredRoot, "Contents/MacOS"));
    File.WriteAllText(Path.Combine(output, "sha256sums.txt"),
        string.Concat(Inventory(output).Select(pair => $"{pair.Value}  {pair.Key}\n")));
    Directory.CreateDirectory(dist);
    foreach (var file in Directory.GetFiles(output))
        File.Move(file, Path.Combine(dist, Path.GetFileName(file)), true);
    Console.WriteLine($"Verified {rid} packages in {dist}");
}
finally { work.Delete(true); }
return 0;

static void Require(string directory, params string[] names)
{
    foreach (var name in names.Concat(["LICENSE", "NOTICE", "runtime/models/model.onnx", "runtime/models/vocab.txt", "runtime/models/bge-small-LICENSE.txt"]))
        if (!File.Exists(Path.Combine(directory, name))) throw new FileNotFoundException(name);
}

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

static void Check(string expected, string actual, bool allowExtra = false)
{
    var files = Inventory(expected);
    var extracted = Inventory(actual);
    if ((!allowExtra && files.Count != extracted.Count) || files.Any(pair => !extracted.TryGetValue(pair.Key, out var hash) || hash != pair.Value))
        throw new InvalidDataException($"Extracted content differs from {expected} in {actual}.");
}

static void Smoke(string directory) => Run(Path.Combine(directory, "novelist"), directory, "--smoke-test", "--software");

static void Run(string command, string directory, params string[] arguments)
{
    Console.WriteLine($"Running {command} {string.Join(' ', arguments)}");
    var info = new ProcessStartInfo(command) { WorkingDirectory = directory, UseShellExecute = false };
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    using var process = Process.Start(info) ?? throw new InvalidOperationException($"Cannot start {command}.");
    if (!process.WaitForExit(arguments.Contains("--smoke-test") ? 180_000 : 900_000))
    {
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
        throw new TimeoutException($"Command timed out {command}.");
    }
    if (process.ExitCode == 0) return;
    var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novelist/logs/desktop.log");
    if (arguments.Contains("--smoke-test") && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" && File.Exists(log))
        Console.Error.WriteLine(string.Join(Environment.NewLine, File.ReadLines(log).TakeLast(100)));
    throw new InvalidOperationException($"{command} exited with {process.ExitCode}.");
}
