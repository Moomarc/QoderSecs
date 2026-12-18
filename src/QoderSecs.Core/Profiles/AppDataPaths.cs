using QoderSecs.Core.Localization;

namespace QoderSecs.Core.Profiles;

/// <summary>
/// 所有数据都放在 exe 旁边的数据目录里，拷到别的机器上就能用。
/// 连接参数只有一份文件；日志按配置 ID 和进程号分目录，多个实例不会互相盖。
/// </summary>
public sealed class AppDataPaths
{
    /// <summary>
    /// 目录名带上程序名：以前叫 data，拷到同事机器上跟别的工具挤在一起，
    /// 根本认不出是谁的，也不敢删。
    /// </summary>
    public const string DataDirectoryName = "QoderSecsData";

    private const string LegacyDataDirectoryName = "data";

    /// <summary>
    /// 内嵌在程序里、启动时解到消息集目录的两份样本库。
    /// 两份都填成即用：sample-msg-rich 是 GEM 常用命令的全量，sample-msg-raw 是较小的子集，
    /// 变量都带能直接发出去的默认值，带 W 的请求都配了标准应答。
    /// 这两个名字同时是 exe 里内嵌资源的后缀，改一处要改两处（见 QoderSecs.App.csproj）。
    /// </summary>
    public const string RichSampleFileName = "sample-msg-rich.sxml";

    public const string RawSampleFileName = "sample-msg-raw.sxml";

    /// <summary>默认消息集目录名：和 logs 同级，放样本库和用户导出的消息库。</summary>
    public const string MessageSetDirectoryName = "message-set";

    /// <summary>启动时按这个顺序解包。两份都缺才需要提示，缺一份也只提示一份。</summary>
    public static readonly IReadOnlyList<string> SampleFileNames = new[]
    {
        RichSampleFileName,
        RawSampleFileName
    };

    public AppDataPaths(string executableDirectory)
    {
        var root = Path.GetFullPath(executableDirectory);
        RootDirectory = root;
        DataDirectory = Path.Combine(root, DataDirectoryName);
        LegacyDataDirectory = Path.Combine(root, LegacyDataDirectoryName);
        SettingsPath = Path.Combine(DataDirectory, "settings.json");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        MessageSetDirectory = Path.Combine(DataDirectory, MessageSetDirectoryName);
        SampleFilePath = Path.Combine(MessageSetDirectory, RichSampleFileName);
        RawSampleFilePath = Path.Combine(MessageSetDirectory, RawSampleFileName);
    }

    /// <summary>exe 所在目录，所有伴生文件都以这儿为根。</summary>
    public string RootDirectory { get; }

    public string DataDirectory { get; }

    /// <summary>改名之前的老目录名，只为兼容保留。</summary>
    public string LegacyDataDirectory { get; }

    public string SettingsPath { get; }

    public string LogsDirectory { get; }

    /// <summary>默认消息集目录：和 logs、settings.json 同层，样本与用户导出的消息库都放这里。</summary>
    public string MessageSetDirectory { get; }

    /// <summary>sample-msg-rich 解出来之后的完整路径。程序只负责在文件不存在时解一份，之后不再管。</summary>
    public string SampleFilePath { get; }

    /// <summary>sample-msg-raw 解出来之后的完整路径，规则同上。</summary>
    public string RawSampleFilePath { get; }

    /// <summary>
    /// 建目录，顺手把老名字的 data 整体改名过来。
    /// 返回值是给界面显示的一句话，null 表示没什么要交代的。
    /// </summary>
    public string? EnsureCreated()
    {
        var notice = MigrateLegacyDirectory();
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(MessageSetDirectory);
        MigrateSampleFiles();
        return notice;
    }

    /// <summary>
    /// 旧版本把样本直接解在 QoderSecsData 第一层；新位置没有同名文件时搬进 message-set。
    /// 两边都有或搬不动时保留旧文件，不覆盖用户改过的内容，也不拦启动。
    /// </summary>
    private void MigrateSampleFiles()
    {
        foreach (var fileName in SampleFileNames)
        {
            var legacyPath = Path.Combine(DataDirectory, fileName);
            var targetPath = Path.Combine(MessageSetDirectory, fileName);
            if (!File.Exists(legacyPath) || File.Exists(targetPath))
            {
                continue;
            }

            try
            {
                File.Move(legacyPath, targetPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 搬不动就留在原处，后续解包必要时会在新目录补一份。
            }
        }
    }

    /// <summary>
    /// 只在「老目录在、新目录不在」时动手，所以正常启动一次也不会碰。
    /// 改不动就不硬来：别的实例正占着这个目录、或者权限不够时，
    /// 老日志原样留在 data 里，程序改用新目录从零开始——
    /// 宁可让人看见一句提示，也不能为了搬目录把日志删了或者卡住启动。
    /// </summary>
    private string? MigrateLegacyDirectory()
    {
        if (!Directory.Exists(LegacyDataDirectory) || Directory.Exists(DataDirectory))
        {
            return null;
        }

        try
        {
            Directory.Move(LegacyDataDirectory, DataDirectory);
            return Loc.T(
                $"旧的 {LegacyDataDirectoryName} 目录已改名为 {DataDirectoryName}。",
                $"Old {LegacyDataDirectoryName} folder was renamed to {DataDirectoryName}.",
                $"이전 {LegacyDataDirectoryName} 폴더의 이름을 {DataDirectoryName}(으)로 바꿨습니다.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Loc.T(
                    $"旧的 {LegacyDataDirectoryName} 目录没能改名为 {DataDirectoryName}",
                    $"Old {LegacyDataDirectoryName} folder could not be renamed to {DataDirectoryName}",
                    $"이전 {LegacyDataDirectoryName} 폴더의 이름을 {DataDirectoryName}(으)로 바꾸지 못했습니다")
                + Loc.T(
                    $"（{exception.Message}）；老日志留在原地，程序改用 {DataDirectoryName}。",
                    $" ({exception.Message}); old logs stay where they are and the app uses {DataDirectoryName} instead.",
                    $" ({exception.Message}). 이전 로그는 그대로 두고 앱은 {DataDirectoryName}을(를) 사용합니다.");
        }
    }

    /// <summary>
    /// 目录名带毫秒：同一个进程里断开马上重连可能落在同一秒内，
    /// 只到秒的话两次会话会写进同一个目录，日志互相搅在一起。
    /// </summary>
    public string CreateSessionDirectory(string profileId, DateTimeOffset startedAt, int processId)
    {
        if (!Guid.TryParseExact(profileId, "N", out _))
        {
            throw new ArgumentException(Loc.T("配置 ID 无效。", "Invalid profile ID.", "잘못된 구성 ID입니다."), nameof(profileId));
        }

        var directory = Path.Combine(
            LogsDirectory,
            profileId,
            $"{startedAt:yyyyMMdd_HHmmssfff}_{processId}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
