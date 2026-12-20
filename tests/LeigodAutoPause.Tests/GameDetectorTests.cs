using System.Text;
using LeigodAutoPause.Config;
using LeigodAutoPause.Games;
using LeigodAutoPause.Leigod;
using LeigodAutoPause.Win32;
using Xunit;

namespace LeigodAutoPause.Tests;

public sealed class GameDetectorTests : IDisposable
{
    // 每个测试独立的临时日志目录，测试完成后自动清理。
    private readonly string _tempDir;

    public GameDetectorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"leigod-games-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    /// <summary>
    /// 验证 Steam libraryfolders.vdf 解析能提取多个磁盘路径并自动还原双反斜杠。
    /// </summary>
    [Fact]
    public void ParseSteamLibraryVdf_ExtractsMultipleDrives()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"		"D:\\Game\\Steam"
                }
                "1"
                {
                    "path"		"F:\\steam"
                }
                "2"
                {
                    "path"		"E:\\GameE\\Steam"
                }
            }
            """;

        List<string> paths = GameLibraryScanner.ParseSteamLibraryVdf(vdf);

        Assert.Equal(3, paths.Count);
        Assert.Equal(@"D:\Game\Steam", paths[0]);
        Assert.Equal(@"F:\steam", paths[1]);
        Assert.Equal(@"E:\GameE\Steam", paths[2]);
    }

    /// <summary>
    /// 验证 Epic 清单解析能正确提取安装目录、显示名与 MainWindowProcessName，并自动跳过虚幻引擎与未完成安装。
    /// </summary>
    [Fact]
    public void ParseEpicManifests_ExtractsInstallLocationAndMainExe_SkipsEngines()
    {
        const string gameItemJson = """
            {
                "bIsIncompleteInstall": false,
                "AppCategories": ["games", "applications"],
                "DisplayName": "Grand Theft Auto V Enhanced",
                "InstallLocation": "D:\\Game\\StandAloneGames\\GTAVEnhanced",
                "MainWindowProcessName": "GTA5_Enhanced.exe"
            }
            """;

        const string engineItemJson = """
            {
                "bIsIncompleteInstall": false,
                "AppCategories": ["engines"],
                "DisplayName": "Unreal Engine",
                "InstallLocation": "D:\\Epic\\UE_5.4",
                "MainWindowProcessName": "UnrealEditor.exe"
            }
            """;

        const string installedDatJson = """
            {
                "InstallationList": [
                    { "InstallLocation": "D:\\Epic\\UE_5.4" },
                    { "InstallLocation": "E:\\GameE\\StandAloneGames\\HogwartsLegacy" }
                ]
            }
            """;

        (string InstallLocation, string? DisplayName, string? MainProcessName)? game = GameLibraryScanner.ParseEpicItemManifestJson(gameItemJson);
        Assert.NotNull(game);
        Assert.Equal("Grand Theft Auto V Enhanced", game.Value.DisplayName);
        Assert.Equal("GTA5_Enhanced.exe", game.Value.MainProcessName);

        Assert.Null(GameLibraryScanner.ParseEpicItemManifestJson(engineItemJson));

        List<string> datDirs = GameLibraryScanner.ParseEpicLauncherInstalledJson(installedDatJson);
        Assert.Single(datDirs);
        Assert.Equal(@"E:\GameE\StandAloneGames\HogwartsLegacy", datDirs[0]);
    }

    /// <summary>
    /// 验证游戏库目录匹配能准确识别游戏本体，并自动过滤启动器、反作弊与崩溃上报进程。
    /// </summary>
    [Fact]
    public void DetectActiveGames_MatchesLibraryPath_AndFiltersLaunchersAndAntiCheat()
    {
        GameLibraryCatalog catalog = new(
            [
                new GameLibraryEntry("Steam", @"D:\Game\Steam\steamapps\common\"),
                new GameLibraryEntry("Epic", @"D:\Game\StandAloneGames\GTAVEnhanced\", "GTA V Enhanced")
            ],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow);

        List<RunningProcessInfo> procs =
        [
            new(100, "steam.exe", @"D:\Game\Steam\steam.exe"),
            new(101, "EasyAntiCheat_EOS.exe", @"D:\Game\Steam\steamapps\common\Apex\EasyAntiCheat_EOS.exe"),
            new(102, "CrashReportClient.exe", @"D:\Game\Steam\steamapps\common\Apex\CrashReportClient.exe"),
            new(103, "r5apex.exe", @"D:\Game\Steam\steamapps\common\Apex\r5apex.exe"),
            new(104, "GTA5_Enhanced.exe", @"D:\Game\StandAloneGames\GTAVEnhanced\GTA5_Enhanced.exe"),
            new(105, "wallpaper32.exe", @"D:\Game\Steam\steamapps\common\wallpaper_engine\wallpaper32.exe"),
            new(106, "helper.exe", @"D:\Game\Steam\steamapps\common\wallpaper_engine\bin\helper.exe")
        ];

        List<DetectedGameProcess> detected = GameProcessDetector.DetectActiveGames(procs, catalog, new AppConfig());

        Assert.Equal(2, detected.Count);
        Assert.Equal("Apex", detected[0].DisplayLabel);
        Assert.Equal("library:Steam", detected[0].MatchSource);
        Assert.Equal("GTA V Enhanced", detected[1].DisplayLabel);
        Assert.Equal("library:Epic", detected[1].MatchSource);
    }

    /// <summary>
    /// 验证自定义白名单可识别非平台独立游戏，且用户忽略黑名单拥有最高优先级。
    /// </summary>
    [Fact]
    public void DetectActiveGames_RespectsCustomWhitelistAndIgnoreList()
    {
        GameLibraryCatalog catalog = new(
            [new GameLibraryEntry("Steam", @"D:\Game\Steam\steamapps\common\")],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow);

        AppConfig config = new()
        {
            CustomGameProcesses = ["MyIndieGame"],
            IgnoredProcesses = ["wallpaper64.exe"]
        };

        List<RunningProcessInfo> procs =
        [
            new(200, "MyIndieGame.exe", @"C:\Portable\MyIndieGame.exe"),
            new(201, "wallpaper64.exe", @"D:\Game\Steam\steamapps\common\wallpaper_engine\wallpaper64.exe")
        ];

        List<DetectedGameProcess> detected = GameProcessDetector.DetectActiveGames(procs, catalog, config);

        Assert.Single(detected);
        Assert.Equal("MyIndieGame.exe", detected[0].ExeName);
        Assert.Equal("custom-exe", detected[0].MatchSource);
    }

    /// <summary>
    /// 验证受反作弊保护导致无法读取完整路径时，仍能通过清单收集的 KnownMainExeNames 兜底识别。
    /// </summary>
    [Fact]
    public void DetectActiveGames_MatchesManifestExeWhenPathUnavailable()
    {
        GameLibraryCatalog catalog = new(
            [],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GTA5_Enhanced.exe" },
            DateTimeOffset.UtcNow);

        List<RunningProcessInfo> procs =
        [
            new(300, "GTA5_Enhanced.exe", null)
        ];

        List<DetectedGameProcess> detected = GameProcessDetector.DetectActiveGames(procs, catalog, new AppConfig());

        Assert.Single(detected);
        Assert.Equal("manifest-exe", detected[0].MatchSource);
        Assert.Equal("GTA5_Enhanced", detected[0].DisplayLabel);
    }

    /// <summary>
    /// 验证 LlogsScanner 能从 main-*.log 解析最新加速状态与游戏中文名，并将 account_token 作为第 3 备份源提取。
    /// </summary>
    [Fact]
    public void LlogsScanner_ExtractsAccelerationStatusAndMainLogToken()
    {
        const string fakeToken = "FakeMainToken_1234567890XYZ";
        string mainFile = Path.Combine(_tempDir, "main-2026-12-19.log");
        string content =
            $"[21736][2026-12-19 19:55:08.495] [debug] notify [accelerating-status-change] {{\"id\":\"12097\",\"status\":\"running\",\"option\":{{\"game_id\":12097,\"game_name\":\"浣熊模拟器\",\"account_token\":\"{fakeToken}\"}}}}\n";
        File.WriteAllText(mainFile, content, Encoding.UTF8);

        AccelerationStatusSnapshot? acc = LlogsScanner.GetLatestAccelerationStatus([_tempDir]);
        Assert.NotNull(acc);
        Assert.True(acc.IsAccelerating);
        Assert.Equal("12097", acc.GameId);
        Assert.Equal("浣熊模拟器", acc.GameName);

        LogTokenHit? hit = LlogsScanner.ExtractLatestToken([_tempDir]);
        Assert.NotNull(hit);
        Assert.Equal(fakeToken, hit.Token);
        Assert.Equal("llogs:main", hit.Source);
    }

    /// <summary>
    /// 验证二级弹窗启动器（CDPR REDlauncher、Paradox、Riot、米哈游、Wargaming）与常见桌面软件均会被过滤。
    /// </summary>
    [Fact]
    public void DetectActiveGames_FiltersSecondaryLaunchersAndNonGameApps()
    {
        GameLibraryCatalog catalog = new(
            [new GameLibraryEntry("Steam", @"D:\Game\Steam\steamapps\common\")],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow);

        List<RunningProcessInfo> procs =
        [
            new(400, "REDlauncher.exe", @"D:\Game\Steam\steamapps\common\Cyberpunk 2077\REDlauncher.exe"),
            new(401, "dowser.exe", @"D:\Game\Steam\steamapps\common\Stellaris\dowser.exe"),
            new(402, "Paradox Launcher.exe", @"D:\Game\Steam\steamapps\common\Stellaris\Paradox Launcher.exe"),
            new(403, "RiotClientServices.exe", @"C:\Riot Games\Riot Client\RiotClientServices.exe"),
            new(404, "HYP.exe", @"C:\Program Files\HoYoPlay\HYP.exe"),
            new(405, "wgc.exe", @"C:\Program Files (x86)\Wargaming.net\GameCenter\wgc.exe"),
            new(406, "chrome.exe", @"D:\Apps\Browser\chrome.exe"),
            new(407, "rider64.exe", @"D:\Apps\IDE\rider64.exe")
        ];

        HashSet<uint> allVisible = [400, 401, 402, 403, 404, 405, 406, 407];
        List<DetectedGameProcess> detected = GameProcessDetector.DetectActiveGames(procs, catalog, new AppConfig(), allVisible, null);

        Assert.Empty(detected);
    }

    /// <summary>
    /// 验证非平台本地单机游戏在拥有可见窗口时可通过 Unity / Unreal / 游戏 SDK 目录指纹零配置识别，
    /// 而无可见窗口的后台辅助进程不会被误报。
    /// </summary>
    [Fact]
    public void DetectActiveGames_HeuristicallyDetectsLocalUnityAndUnrealAndSdkGames_OnlyWhenVisible()
    {
        string unityDir = Path.Combine(_tempDir, "LocalUnityGame");
        string sdkDir = Path.Combine(_tempDir, "LocalSdkGame", "Binaries", "Win64");
        string ueDir = Path.Combine(_tempDir, "LocalUeGame", "Binaries", "Win64");
        Directory.CreateDirectory(unityDir);
        Directory.CreateDirectory(sdkDir);
        Directory.CreateDirectory(ueDir);

        File.WriteAllText(Path.Combine(unityDir, "UnityPlayer.dll"), "stub");
        File.WriteAllText(Path.Combine(sdkDir, "steam_api64.dll"), "stub");

        GameLibraryCatalog catalog = new([], new HashSet<string>(StringComparer.OrdinalIgnoreCase), DateTimeOffset.UtcNow);
        List<RunningProcessInfo> procs =
        [
            new(501, "MyUnityGame.exe", Path.Combine(unityDir, "MyUnityGame.exe")),
            new(502, "HiddenUnityService.exe", Path.Combine(unityDir, "HiddenUnityService.exe")),
            new(503, "CoolGame.exe", Path.Combine(sdkDir, "CoolGame.exe")),
            new(504, "AwesomeGame-Win64-Shipping.exe", Path.Combine(ueDir, "AwesomeGame-Win64-Shipping.exe"))
        ];

        HashSet<uint> visiblePids = [501, 503, 504];
        List<DetectedGameProcess> detected = GameProcessDetector.DetectActiveGames(procs, catalog, new AppConfig(), visiblePids, null);

        Assert.Equal(3, detected.Count);
        Assert.Contains(detected, g => g.ProcessId == 501 && g.MatchSource == "local-engine:Unity");
        Assert.Contains(detected, g => g.ProcessId == 503 && g.MatchSource == "local-engine:GameSDK");
        Assert.Contains(detected, g => g.ProcessId == 504 && g.MatchSource == "local-engine:Unreal");
    }

    /// <summary>
    /// 验证独占全屏 Direct3D 前台进程能识别任意本地全屏游戏，且不会误报浏览器等桌面软件。
    /// </summary>
    [Fact]
    public void DetectActiveGames_DetectsExclusiveFullscreenD3dLocalGame()
    {
        GameLibraryCatalog catalog = new([], new HashSet<string>(StringComparer.OrdinalIgnoreCase), DateTimeOffset.UtcNow);
        List<RunningProcessInfo> procs =
        [
            new(601, "RetroEmulator.exe", @"D:\Emulators\PCSX2\RetroEmulator.exe"),
            new(602, "chrome.exe", @"D:\Browser\chrome.exe")
        ];

        List<DetectedGameProcess> gameHit = GameProcessDetector.DetectActiveGames(procs, catalog, new AppConfig(), null, 601);
        Assert.Single(gameHit);
        Assert.Equal("local-fullscreen:D3D", gameHit[0].MatchSource);

        List<DetectedGameProcess> browserIgnored = GameProcessDetector.DetectActiveGames(procs, catalog, new AppConfig(), null, 602);
        Assert.Empty(browserIgnored);
    }

    /// <summary>
    /// 验证零分配进程名预过滤器正确跳过系统常驻进程与内置黑名单，同时放行用户显式白名单与真实游戏进程。
    /// </summary>
    [Fact]
    public void ShouldSkipProcessName_SkipsSystemAndRespectsUserOverrides()
    {
        HashSet<string> userIgnored = GameProcessDetector.BuildNormalizedExeSet(["myignored.exe"]);
        HashSet<string> userCustom = GameProcessDetector.BuildNormalizedExeSet(["svchost.exe", "indiegame.exe"]);

        Assert.True(GameProcessDetector.ShouldSkipProcessName("csrss.exe".AsSpan(), userIgnored, userCustom));
        Assert.True(GameProcessDetector.ShouldSkipProcessName("msedgewebview2.exe".AsSpan(), userIgnored, userCustom));
        Assert.True(GameProcessDetector.ShouldSkipProcessName("myignored.exe".AsSpan(), userIgnored, userCustom));
        Assert.True(GameProcessDetector.ShouldSkipProcessName("CrashReportClient.exe".AsSpan(), userIgnored, userCustom));
        Assert.False(GameProcessDetector.ShouldSkipProcessName("svchost.exe".AsSpan(), userIgnored, userCustom));
        Assert.False(GameProcessDetector.ShouldSkipProcessName("indiegame.exe".AsSpan(), userIgnored, userCustom));
        Assert.False(GameProcessDetector.ShouldSkipProcessName("BigWalk.exe".AsSpan(), userIgnored, userCustom));
    }

    /// <summary>
    /// 验证 DetectActiveGames 支持原地复用 outputBuffer 并在每轮自动清空旧结果，同时校验 AppVersion 为三段式版本号。
    /// </summary>
    [Fact]
    public void DetectActiveGames_ReusesOutputBuffer_AndAppVersionIsValid()
    {
        GameLibraryCatalog catalog = new(
            [new GameLibraryEntry("Steam", @"D:\Game\Steam\steamapps\common\")],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow);

        List<DetectedGameProcess> buffer = new()
        {
            new DetectedGameProcess(999, "stale.exe", null, "custom-exe", "Stale")
        };

        List<RunningProcessInfo> procs =
        [
            new(123, "r5apex.exe", @"D:\Game\Steam\steamapps\common\Apex\r5apex.exe")
        ];

        List<DetectedGameProcess> result = GameProcessDetector.DetectActiveGames(
            procs,
            catalog,
            new AppConfig(),
            outputBuffer: buffer);

        Assert.Same(buffer, result);
        Assert.Single(buffer);
        Assert.Equal("Apex", buffer[0].DisplayLabel);
        Assert.Matches(@"^\d+\.\d+\.\d+$", AppPaths.AppVersion);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // 测试临时目录清理失败不影响断言结果。
        }
    }
}
