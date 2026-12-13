using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DfoServer.Game.Activity;

// 每日活跃度可编辑配置：服务端启动时读取 exe 同目录 activeness.json。
// 任务 Id 1-8 与奖励 Id 1-3 对应客户端 APS2 固定槽位，名称/积分/目标/奖励道具均可改。
internal sealed class ActivenessTaskConfig
{
    public int Id { get; set; }
    public int Target { get; set; }
    public int Points { get; set; }
    public string Name { get; set; } = "";
    public string Detail { get; set; } = "";
}

internal sealed class ActivenessRewardItemConfig
{
    public int ItemId { get; set; }
    public int Count { get; set; }
    public string Name { get; set; } = "";
}

internal sealed class ActivenessRewardConfig
{
    public int Id { get; set; }
    public int Required { get; set; }
    public string MailText { get; set; } = "";
    public List<ActivenessRewardItemConfig> Items { get; set; } = [];
}

internal sealed class ActivenessConfigFile
{
    public int ResetHour { get; set; } = 6;
    public List<ActivenessTaskConfig> Tasks { get; set; } = [];
    public List<ActivenessRewardConfig> Rewards { get; set; } = [];
}

internal static class ActivenessConfig
{
    public const string FileName = "activeness.json";

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static int ResetHour { get; private set; }
    public static ImmutableArray<ActivenessTaskConfig> Tasks { get; private set; }
    public static ImmutableArray<ActivenessRewardConfig> Rewards { get; private set; }
    public static byte[] WireText { get; private set; } = [];

    static readonly object Sync = new();

    static ActivenessConfig() => Load();

    // GM 保存后立即重载，在线客户端下次打开面板即可读到新配置。
    public static void Reload() => Load();

    static void Load()
    {
        lock (Sync)
        {
            ActivenessConfigFile chosen = Defaults();
            string path = Path.Combine(AppContext.BaseDirectory, FileName);
            try
            {
                if (!File.Exists(path))
                {
                    File.WriteAllText(path, JsonSerializer.Serialize(chosen, Json), new UTF8Encoding(false));
                    Console.WriteLine($"[activeness] 已生成默认配置: {path}");
                }
                else
                {
                    var loaded = JsonSerializer.Deserialize<ActivenessConfigFile>(File.ReadAllText(path), Json)
                        ?? throw new InvalidDataException("配置为空");
                    Validate(loaded);
                    chosen = loaded;
                    Console.WriteLine($"[activeness] 已读取配置: {path}");
                }
            }
            catch (Exception error)
            {
                Console.WriteLine($"[activeness] 配置无效，使用内置默认值: {error.Message}");
                chosen = Defaults();
            }

            ResetHour = chosen.ResetHour;
            Tasks = [.. chosen.Tasks.OrderBy(task => task.Id).Select(Normalize)];
            Rewards = [.. chosen.Rewards.OrderBy(reward => reward.Id).Select(Normalize)];
            WireText = BuildWire();
        }
    }

    // GM 页面读取的深拷贝，避免外部修改正在使用的目录对象。
    public static ActivenessConfigFile Snapshot()
    {
        lock (Sync)
        {
            return new ActivenessConfigFile
            {
                ResetHour = ResetHour,
                Tasks = [.. Tasks.Select(task => new ActivenessTaskConfig
                {
                    Id = task.Id, Target = task.Target, Points = task.Points, Name = task.Name, Detail = task.Detail,
                })],
                Rewards = [.. Rewards.Select(reward => new ActivenessRewardConfig
                {
                    Id = reward.Id, Required = reward.Required, MailText = reward.MailText,
                    Items = [.. reward.Items.Select(item => new ActivenessRewardItemConfig
                    {
                        ItemId = item.ItemId, Count = item.Count, Name = item.Name,
                    })],
                })],
            };
        }
    }

    // GM 保存：先校验，再落盘并装载；校验失败不覆盖现有文件。
    public static void Save(ActivenessConfigFile file)
    {
        Validate(file);
        string path = Path.Combine(AppContext.BaseDirectory, FileName);
        lock (Sync)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(file, Json), new UTF8Encoding(false));
        }
        Load();
    }

    static ActivenessTaskConfig Normalize(ActivenessTaskConfig task) => new()
    {
        Id = task.Id,
        Target = task.Target,
        Points = task.Points,
        Name = Clean(task.Name),
        Detail = Clean(task.Detail),
    };

    static ActivenessRewardConfig Normalize(ActivenessRewardConfig reward) => new()
    {
        Id = reward.Id,
        Required = reward.Required,
        MailText = Clean(reward.MailText),
        Items = [.. reward.Items.Select(item => new ActivenessRewardItemConfig
        {
            ItemId = item.ItemId,
            Count = item.Count,
            Name = Clean(item.Name),
        })],
    };

    static string Clean(string? text) =>
        (text ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();

    static void Validate(ActivenessConfigFile file)
    {
        if (file.ResetHour is < 0 or > 23) throw new InvalidDataException("ResetHour 必须是 0-23");
        if (file.Tasks.Count != 8) throw new InvalidDataException("Tasks 必须正好 8 项");
        if (file.Tasks.Select(task => task.Id).Distinct().Count() != 8 ||
            file.Tasks.Any(task => task.Id is < 1 or > 8))
            throw new InvalidDataException("Tasks 的 Id 必须是 1-8");
        foreach (var task in file.Tasks)
        {
            if (task.Target is < 1 or > 65535) throw new InvalidDataException($"任务 {task.Id} 的 Target 超出范围");
            if (task.Points is < 1 or > 65535) throw new InvalidDataException($"任务 {task.Id} 的 Points 超出范围");
            if (string.IsNullOrWhiteSpace(task.Name)) throw new InvalidDataException($"任务 {task.Id} 缺少 Name");
        }
        if (file.Rewards.Count != 3) throw new InvalidDataException("Rewards 必须正好 3 档");
        if (file.Rewards.Select(reward => reward.Id).Distinct().Count() != 3 ||
            file.Rewards.Any(reward => reward.Id is < 1 or > 3))
            throw new InvalidDataException("Rewards 的 Id 必须是 1-3");
        int previous = 0;
        foreach (var reward in file.Rewards.OrderBy(reward => reward.Id))
        {
            if (reward.Required is < 1 or > 65535 || reward.Required <= previous)
                throw new InvalidDataException($"奖励 {reward.Id} 的 Required 必须递增且在 1-65535");
            previous = reward.Required;
            if (reward.Items.Count is < 1 or > 3)
                throw new InvalidDataException($"奖励 {reward.Id} 的 Items 必须是 1-3 项");
            foreach (var item in reward.Items)
            {
                if (item.ItemId <= 0) throw new InvalidDataException($"奖励 {reward.Id} 存在无效 ItemId");
                if (item.Count <= 0) throw new InvalidDataException($"奖励 {reward.Id} 存在无效 Count");
                if (string.IsNullOrWhiteSpace(item.Name)) throw new InvalidDataException($"奖励 {reward.Id} 缺少道具 Name");
            }
        }
    }

    static ActivenessConfigFile Defaults() => new()
    {
        ResetHour = 6,
        Tasks =
        [
            new() { Id = 1, Target = 1, Points = 10, Name = "完成深渊派对", Detail = "击败任意一只深渊怪物即可完成。" },
            new() { Id = 2, Target = 1, Points = 10, Name = "通关魔界裂缝", Detail = "成功通关一次魔界裂缝。" },
            new() { Id = 3, Target = 1, Points = 50, Name = "通关艾肯副本", Detail = "成功通关一次艾肯副本。" },
            new() { Id = 4, Target = 1, Points = 100, Name = "完成团队攻坚", Detail = "完成卢克、超时空或普雷团队攻坚。" },
            new() { Id = 5, Target = 1, Points = 10, Name = "开启赛丽亚的幸运", Detail = "开启任一赛丽亚的幸运一次。" },
            new() { Id = 6, Target = 100, Points = 20, Name = "消耗100点疲劳值", Detail = "今日累计实际消耗100点疲劳值。" },
            new() { Id = 7, Target = 1, Points = 10, Name = "通关异次元裂缝", Detail = "成功通关一次异次元裂缝。" },
            new() { Id = 8, Target = 1, Points = 10, Name = "通关史诗之路", Detail = "成功通关一次史诗之路。" },
        ],
        Rewards =
        [
            new()
            {
                Id = 1, Required = 30,
                MailText = "每日活跃度30点奖励已发放，请到邮件附件领取。",
                Items =
                [
                    new() { ItemId = 2681917, Count = 500, Name = "欢乐代币" },
                    new() { ItemId = 990027401, Count = 1, Name = "100点疲劳药" },
                    new() { ItemId = 3330, Count = 500, Name = "深渊邀请函" },
                ],
            },
            new()
            {
                Id = 2, Required = 50,
                MailText = "每日活跃度50点奖励已发放，请到邮件附件领取。",
                Items =
                [
                    new() { ItemId = 2681917, Count = 500, Name = "欢乐代币" },
                    new() { ItemId = 990027402, Count = 1, Name = "100点疲劳药" },
                    new() { ItemId = 3330, Count = 500, Name = "深渊邀请函" },
                ],
            },
            new()
            {
                Id = 3, Required = 100,
                MailText = "每日活跃度100点奖励已发放，请到邮件附件领取。",
                Items =
                [
                    new() { ItemId = 2681917, Count = 5500, Name = "欢乐代币" },
                    new() { ItemId = 990027403, Count = 1, Name = "156点疲劳药" },
                    new() { ItemId = 3330, Count = 500, Name = "深渊邀请函" },
                ],
            },
        ],
    };

    static byte[] BuildWire()
    {
        var text = new StringBuilder();
        text.Append("ACP1\n");
        text.Append("R\t").Append(ResetHour).Append('\n');
        foreach (var task in Tasks)
            text.Append("T\t").Append(task.Id).Append('\t').Append(task.Points).Append('\t')
                .Append(task.Target).Append('\t').Append(task.Name).Append('\t').Append(task.Detail).Append('\n');
        foreach (var reward in Rewards)
        {
            text.Append("W\t").Append(reward.Id).Append('\t').Append(reward.Required);
            foreach (var item in reward.Items)
                text.Append('\t').Append(item.Name).Append('\t').Append(item.Count).Append('\t').Append(item.ItemId);
            text.Append('\n');
        }
        return Encoding.UTF8.GetBytes(text.ToString());
    }
}
