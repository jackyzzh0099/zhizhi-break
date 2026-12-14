using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace PixelMouse;

internal enum Reminder { Break, Water }

internal sealed record Preferences
{
    public bool BreakEnabled { get; init; } = true;
    public bool WaterEnabled { get; init; } = true;
    public int BreakMinutes { get; init; } = 60;
    public int WaterMinutes { get; init; } = 45;
    public int SnoozeMinutes { get; init; } = 10;
    public bool RealCursor { get; init; }
    [JsonIgnore] public bool StartWithWindows { get; init; }

    internal int Minutes(Reminder kind) => kind == Reminder.Break ? BreakMinutes : WaterMinutes;
    internal bool Enabled(Reminder kind) => kind == Reminder.Break ? BreakEnabled : WaterEnabled;
    internal bool Valid => BreakMinutes is >= 1 and <= 720 && WaterMinutes is >= 1 and <= 720 &&
        SnoozeMinutes is >= 1 and <= 120;
}

internal static class StartupRegistration
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ZhizhiBreak";

    internal static bool Enabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunPath);
            return key?.GetValue(ValueName) is string;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    internal static string ForExecutable(string path) => $"\"{path}\" --tray";

    internal static void Set(bool enabled)
    {
        if (!enabled)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(RunPath,true);
            existing?.DeleteValue(ValueName,false);
            return;
        }
        string exe = Environment.ProcessPath ?? throw new IOException("Executable path unavailable.");
        string command = ForExecutable(exe);
        if (command.Length > 260) throw new IOException("Startup command exceeds the Windows Run key limit.");
        using var key = Registry.CurrentUser.CreateSubKey(RunPath,true) ?? throw new IOException("Cannot open Startup settings.");
        key.SetValue(ValueName,command,RegistryValueKind.String);
    }
}

internal static class PreferenceFile
{
    private static readonly string DirectoryPath = Environment.GetEnvironmentVariable("PIXELMOUSE_DATA_DIR") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PixelMouse");
    internal static string DialoguePath => Path.Combine(DirectoryPath,"dialogue.json");
    private static string Config => Path.Combine(DirectoryPath, "settings.json");

    internal static Preferences Read()
    {
        try
        {
            var settings = File.Exists(Config) ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Config)) : null;
            return settings is { Valid: true } ? settings : new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal static void Save(Preferences settings)
    {
        Directory.CreateDirectory(DirectoryPath);
        string temp = Config + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, Config, true);
    }
}

internal sealed class ReminderSchedule
{
    private readonly Dictionary<Reminder, DateTimeOffset> due = new();
    private DateTimeOffset readyAt;
    internal DateTimeOffset PauseUntil { get; private set; }

    internal void Apply(Preferences current, Preferences? previous, DateTimeOffset now)
    {
        foreach (Reminder kind in Enum.GetValues<Reminder>())
        {
            if (!current.Enabled(kind)) due.Remove(kind);
            else if (previous is null || !previous.Enabled(kind) || current.Minutes(kind) != previous.Minutes(kind))
                due[kind] = now.AddMinutes(current.Minutes(kind));
        }
    }

    internal Reminder? Next(DateTimeOffset now)
    {
        if (now < PauseUntil || now < readyAt) return null;
        return due.OrderBy(pair => pair.Value).Where(pair => pair.Value <= now)
            .Select(pair => (Reminder?)pair.Key).FirstOrDefault();
    }

    internal DateTimeOffset? Due(Reminder kind) => due.TryGetValue(kind, out var time) ? time : null;

    internal void Finish(Reminder kind, int minutes, DateTimeOffset now, DateTimeOffset? decisionTime = null)
    {
        if (due.ContainsKey(kind)) due[kind] = (decisionTime ?? now).AddMinutes(minutes);
        readyAt = now.AddSeconds(15);
    }

    internal void ResumeDevice(Preferences preferences, DateTimeOffset now)
    {
        foreach (Reminder kind in due.Keys.ToArray())
            if (due[kind] <= now) due[kind] = now.AddMinutes(preferences.Minutes(kind));
    }

    internal void Pause(DateTimeOffset now)
    {
        PauseUntil = now.AddMinutes(30);
        ResumeDeviceAtPauseEnd();
    }

    private void ResumeDeviceAtPauseEnd()
    {
        int seconds = 1;
        foreach (Reminder kind in due.OrderBy(pair => pair.Value).Select(pair => pair.Key).ToArray())
        {
            if (due[kind] < PauseUntil) due[kind] = PauseUntil.AddSeconds(seconds);
            seconds += 15;
        }
    }

    internal void Unpause(Preferences preferences, DateTimeOffset now)
    {
        PauseUntil = default;
        Apply(preferences, null, now);
    }
}

internal sealed class Artwork
{
    internal const double AnchorX = 230.0 / 3;
    internal sealed record Frame(BitmapSource Bitmap, BitmapSource Shadow, double AnchorY, System.Windows.Point? GripTip, byte[] Alpha)
    {
        internal bool Hits(double x,double y)
        {
            int px = (int)Math.Floor(x), py = (int)Math.Floor(y);
            int width = Bitmap.PixelWidth;
            return px >= 0 && px < width && py >= 0 && py < Bitmap.PixelHeight && Alpha[py*width+px] >= 120;
        }
    }
    internal sealed record ClipFrame(string Name, int Milliseconds);
    private readonly Dictionary<string, Frame> frames = new();
    private readonly Dictionary<string, (ClipFrame[] Frames, int Duration, bool Loop)> clips = new();

    internal static Stream Resource(string file) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream("PixelMouse.Assets." + file) ??
        throw new InvalidDataException($"Missing asset: {file}");

    internal Artwork()
    {
        using var archive = new ZipArchive(Resource("mouse.zip"));
        using var json = JsonDocument.Parse(archive.GetEntry("animations.json")!.Open());
        foreach (var entry in json.RootElement.GetProperty("frames").EnumerateObject())
        {
            var properties = entry.Value;
            using var stream = archive.GetEntry(properties.GetProperty("path").GetString()!)!.Open();
            using var png = new MemoryStream();
            stream.CopyTo(png);
            png.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.StreamSource = png;
            bitmap.EndInit();
            if (bitmap.CanFreeze) bitmap.Freeze();
            var bgra = new FormatConvertedBitmap(bitmap,PixelFormats.Bgra32,null,0);
            int count = bitmap.PixelWidth*bitmap.PixelHeight;
            var pixels = new byte[count*4];
            var alpha = new byte[count];
            bgra.CopyPixels(pixels,bitmap.PixelWidth*4,0);
            for (int index=0; index<pixels.Length; index+=4)
            {
                alpha[index/4] = pixels[index+3];
                pixels[index] = 74;
                pixels[index+1] = 50;
                pixels[index+2] = 30;
            }
            var shadow = BitmapSource.Create(bitmap.PixelWidth,bitmap.PixelHeight,96,96,
                PixelFormats.Bgra32,null,pixels,bitmap.PixelWidth*4);
            shadow.Freeze();
            frames.Add(entry.Name, new(bitmap, shadow, properties.GetProperty("ground_anchor_px")[1].GetInt32() / 3.0,
                entry.Name switch
                {
                    "hold" => new(83,80),
                    "hop_01" => new(82,84),
                    "hop_02" => new(84,75),
                    "hop_03" => new(85,76),
                    "hop_04" => new(83,78),
                    _ => null
                },alpha));
        }
        foreach (var entry in json.RootElement.GetProperty("clips").EnumerateObject())
        {
            var sequence = entry.Value.GetProperty("frames").EnumerateArray().Select(frame => new ClipFrame(
                frame.GetProperty("frame").GetString()!, frame.GetProperty("duration_ms").GetInt32())).ToArray();
            clips.Add(entry.Name, (sequence, sequence.Sum(frame => frame.Milliseconds), entry.Value.GetProperty("loop").GetBoolean()));
        }
    }

    // Frames are built once. The paws stay anchored to the monitor while the
    // head leans out, looks around and draws back before the first step.
    private readonly Dictionary<int,Frame> peeks = new();
    internal Frame Peek(double seconds)
    {
        int step = Math.Clamp((int)(seconds*24),0,29);
        if (peeks.TryGetValue(step,out var cached)) return cached;
        const int size=148;
        byte[] pixels = new byte[size*size*4], alpha = new byte[size*size];
        int center = step switch
        {
            < 5 => 0, < 13 => (int)(68*(1-Math.Pow((13-step)/9.0,2))),
            < 20 => 68, < 25 => 71, _ => 71-(step-24)*7
        };
        int tilt = step < 18 ? 1 : -1;
        int rise = step < 14 ? 4 : step < 21 ? 0 : 3;
        var head = Get("attention_idle").Bitmap;
        var source = new byte[pixels.Length];
        new FormatConvertedBitmap(head,PixelFormats.Bgra32,null,0).CopyPixels(source,size*4,0);
        for(int y=29;y<91;y++)
        for(int x=34;x<119;x++)
        {
            int dx=x-77, dy=y-62;
            int u=center+dx-tilt*dy/8, v=y+rise+tilt*dx/8;
            if(u<50 || step<5 || (y>85 && Math.Abs(dx)>13))continue;
            Buffer.BlockCopy(source,4*(y*size+x),pixels,4*(v*size+u),4);
        }
        string[] paw = ["..####....","####pp##..","ppppppph#.","ppphppppp#","ppppppppp#","ppp#pp#pp#","ppp#pp#p#.","########.."];
        void Grip(int y,int progress)
        {
            for(int row=0;row<paw.Length;row++)
            for(int col=0;col<paw[row].Length;col++)
            {
                char c=paw[row][col];
                if(c=='.') continue;
                for(int i=0;i<2;i++)
                for(int j=0;j<2;j++)
                {
                    int x=50+col*2+i-Math.Max(0,3-progress)*5;
                    if(x<50)continue;
                    int k=4*((y+2*row+j)*size+x);
                    (byte r,byte g,byte b)=c switch
                    {
                        '#' => ((byte)52,(byte)49,(byte)67),
                        'h' => ((byte)255,(byte)233,(byte)239),
                        _ => ((byte)241,(byte)192,(byte)207)
                    };
                    pixels[k]=b;pixels[k+1]=g;pixels[k+2]=r;pixels[k+3]=255;
                }
            }
        }
        Grip(86,step);
        Grip(25,step-3);
        BitmapSource Freeze()
        {
            var b=BitmapSource.Create(size,size,96,96,PixelFormats.Bgra32,null,pixels,size*4);
            b.Freeze();return b;
        }
        var sprite=Freeze();
        for(int i=0;i<alpha.Length;i++)
        {
            alpha[i]=pixels[i*4+3];
            pixels[i*4]=74;pixels[i*4+1]=50;pixels[i*4+2]=30;
        }
        return peeks[step]=new(sprite,Freeze(),124,null,alpha);
    }

    internal Frame Get(string name) => frames[name];

    internal Frame At(string name, double seconds)
    {
        var clip = clips[name];
        int remaining = Math.Max(0, (int)(seconds * 1000));
        remaining = clip.Loop ? remaining % clip.Duration : Math.Min(remaining, clip.Duration - 1);
        foreach (var step in clip.Frames)
        {
            if (remaining < step.Milliseconds) return frames[step.Name];
            remaining -= step.Milliseconds;
        }
        return frames[clip.Frames[^1].Name];
    }
}

internal sealed class Dialogue
{
    private readonly Dictionary<string,List<int>> seen = new();
    private readonly string? history;
    private System.Threading.Tasks.Task pending = System.Threading.Tasks.Task.CompletedTask;

    internal Dialogue(string? history = null)
    {
        this.history = history;
        if (history is null) return;
        try
        {
            if (new FileInfo(history) is { Exists:true, Length: <= 65536 })
                seen = JsonSerializer.Deserialize<Dictionary<string,List<int>>>(File.ReadAllText(history)) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException or JsonException)
        {
            // History is optional, including on read-only profiles.
        }
    }

    private void SaveHistory()
    {
        if (history is null) return;
        string snapshot = JsonSerializer.Serialize(seen);
        pending = pending.ContinueWith(_ =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(history)!);
                File.WriteAllText(history+".tmp",snapshot);
                File.Move(history+".tmp",history,true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException) { }
        },System.Threading.Tasks.TaskScheduler.Default);
    }

    internal void Flush() => pending.Wait(TimeSpan.FromSeconds(1));

    private static readonly string[] BreakFirst =
    {
        "辛苦整整{0}啦～该站起来走走了！", "{0}过去啦，起来伸个懒腰吧！",
        "吱吱巡逻到这里。{0}啦，肩膀可以放个假了！", "你已经忙了{0}，起身走两步吧，我给你让路。",
        "叮！{0}到啦。来看看窗外，顺便活动一下？", "坐了{0}啦，借身体两分钟，站起来晃晃。",
        "专注了{0}，现在轮到腿脚活动一下啦。", "吱吱来换班！{0}啦，去走一小圈吧。",
        "已经坐了{0}呀。起来走两步，顺便看看外面是什么天气。",
        "{0}过去啦。脚跟落地，肩膀放松，再慢慢站起来。",
        "吱吱探头！这一坐就是{0}，现在起来活动活动吧。",
        "忙了{0}，手上的事先停一停。站起来呼口气也好呀。",
        "到{0}啦，椅子借你坐了这么久，也该让它歇会儿啦。",
        "过去{0}啦。走到门口再回来，算你和吱吱一起散了趟步。",
        "这么专心呀，一转眼就{0}了。起来伸伸胳膊吧。",
        "吱吱刚伸完懒腰。你也坐了{0}，要不要一起？",
        "{0}过去啦。先站一会儿，再决定接下来做什么也行。"
    };
    private static readonly string[] WaterFirst =
    {
        "真棒！专注了{0}！现在去接一杯热水暖暖身子吧！", "{0}到啦，端起杯子喝两口水吧～",
        "路过看看你的杯子。过了{0}，它该添水了吗？", "忙了{0}啦，先喝一小口，工作等你回来。",
        "吱吱播报：过去{0}了，记得给自己倒杯水！", "{0}过去啦，去接水的路上也能顺便走两步。",
        "喝水时间到～{0}，够吱吱想念水杯好几回了。", "你的杯子在等你。已经{0}啦，喝两口再继续吧！",
        "一眨眼就{0}了。看看杯子还有没有水，喝几口吧。",
        "忙了{0}啦。水就在手边的话，先抿一口，慢慢喝。",
        "吱吱探头看看杯子。{0}过去啦，该给自己添点水了。",
        "又是认真做事的{0}。趁这个小空档，去接杯温水吧。",
        "{0}到啦。杯子要是空了，趁现在去接一点，回来接着忙。",
        "过了{0}，吱吱来提醒你润润嗓子。两小口也可以呀。",
        "这{0}辛苦啦。把手从键盘上挪一挪，去拿水杯吧。",
        "吱吱端不动你的杯子，只好来喊你啦。已经过了{0}，喝两口吧！",
        "{0}过得真快。去接点水，路上也顺便松松肩膀。"
    };
    private static readonly string[] Push =
    {
        "真的真的该{0}啦！", "我抱稳啦。现在可以去{0}了吗？", "吱吱再请求一次，去{0}吧～",
        "看我跳了两下！你也去{0}一下好不好？", "就借你一小会儿，先去{0}吧。",
        "抓到箭头啦！等你{0}回来，我再向你打招呼。", "我都跑过来了，给自己留点时间{0}吧！",
        "认真请求一次：去{0}，好吗？",
        "我就再提醒这一回。手上的事放一放，去{0}吧。",
        "你的指针在我怀里呢。趁这会儿{0}，好不好？",
        "还在忙呀？等这一小段做完，咱们就{0}。",
        "我轻轻催一下。刚才太专心的话，现在记得{0}哦。",
        "给自己留个小空档吧。先{0}，回来我们再继续。",
        "吱吱都抱出汗了。你去{0}，我也顺便喘口气。",
        "这次悄悄说，去{0}吧。我替你看一眼桌面。",
        "你看，箭头都慢下来了。咱们也慢一点，先去{0}吧。"
    };
    private static readonly string[] Ask =
    {
        "唔……现在真的不能{0}吗？", "哎呀。真的要等忙完再{0}吗？", "我坐好啦。你真的先不{0}吗？",
        "那……是等会儿再{0}吗？", "吱吱再问一遍，真的现在不{0}吗？", "我拍拍灰。你确定先忙，等会儿再{0}？",
        "欸……就一小会儿，也不能去{0}吗？", "好吧，我先听你说。现在真的不去{0}吗？",
        "我坐这里问最后一次。你想等会儿再{0}吗？",
        "我把指针还你啦。现在去{0}，还是再忙一小会儿？",
        "手上的事还差一点吗？那要我等会儿再叫你{0}吗？",
        "我听你的。现在就{0}，还是把提醒往后挪一挪？",
        "吱吱安静一小会儿了。现在方便{0}了吗？",
        "你还想先做完这一段？好呀。咱们等会儿再{0}？",
        "我只问这一次啦。要不要现在{0}，给手放个假？",
        "我把路让开啦。现在去{0}，还是我稍后再来？"
    };
    private static readonly string[] Bye =
    {
        "好吧……忙完记得起来走走，也多喝点水。注意身体，加油呀！", "那我先走啦。等手头这件事忙完，记得{0}哦。",
        "明白啦，我去边上等。你等会儿也记得{0}。", "好，那我慢慢回去啦。忙完了记得{0}，别忘了自己。",
        "那你先加油！做完这一段，记得{0}。", "我把路让出来啦。等你忙完，去{0}就好。",
        "好吧……我先回窝。工作忙完了，也给自己留点时间{0}哦。", "收到。下次碰面前，抽空{0}吧。加油！",
        "好，先忙你的。我回去等会儿，再来叫你{0}。",
        "那我轻轻走啦。手上的事做完，别忘了{0}哦。",
        "知道啦。我回小窝打个盹，你忙完记得{0}。",
        "这边都让开啦。你安心收个尾，待会儿记得{0}。",
        "不用赶，慢慢把这件事做完。之后找个空档{0}吧。",
        "好吧，待会儿见。想起吱吱的时候，也记得{0}哦。",
        "我先把话说完就走啦。忙归忙，也要给自己留时间{0}。",
        "那就说定了，先把这段做完，再{0}。给你挥挥手！"
    };
    private static readonly string[] Petted =
    {
        "怎么了？要我陪你吗？好啊，我回小窝陪你一起舒舒服服地休息～",
        "怎么了？别摸我啦，赶紧休息一下吧～～",
        "吱？我在呢。你先伸个懒腰，我回窝等你。",
        "收到一个摸摸！现在也给肩膀放个小假吧。",
        "是要我陪你坐一会儿吗？好呀。你先把杯子拿过来。",
        "被你发现啦。好吧，吱吱陪你歇一会儿，手也歇一会儿哦。",
        "叫我呀？慢慢来。先喝口水，我就在小窝里。",
        "摸一下就够啦！再摸的话，轮到我监督你伸懒腰了。",
        "你忙了这么久，我来陪你歇一歇。等会儿见～",
        "别担心，我回小窝也能陪着你。现在轮到你歇一会儿啦。",
        "吱？是叫我吗？我在这儿。咱们一起停一小会儿吧。",
        "你摸到我的小耳朵啦。好了，现在把肩膀往下放一放。",
        "嘿嘿，收到。吱吱回去歇脚，你也让眼睛看看远处吧。",
        "忙累啦？我陪你安静几秒，什么都不用做。",
        "嘘，别挠我痒痒。我正准备回窝，你也去伸个懒腰吧。",
        "要陪伴的话，吱吱有空。咱们先一起喝两口水吧。",
        "我转过来啦。你不用一直撑着，停一会儿也挺好。",
        "击掌就免啦，我的爪子太小。你摸一下，我就乖乖回窝歇着。"
    };
    private static readonly string[] PickedUp =
    {
        "吱？脚怎么离地啦？", "别玩我啦，我的小脚还想踩地呢！",
        "欸，被你提起来啦。轻一点喔。", "慢一点，我还没准备好呢！",
        "我能自己走路啦，找个地方放我下来吧。", "哎哟，我的尾巴都悬空了！",
        "从这里看桌面好大呀……看够了，可以下去啦。"
    };
    private static readonly string[] Swayed =
    {
        "别晃啦，我要晕了！", "慢、慢一点！我的耳朵都跟不上啦。",
        "好啦好啦，给小爪子一个落脚的地方吧。", "唔，天花板怎么跑到那边去了？",
        "尾巴都绕晕啦！让我缓缓嘛。", "我在摇，你也要记得让手腕歇一歇呀。",
        "等一下，我想看清楚地板在哪边……"
    };
    private static readonly string[] Landed =
    {
        "呜……让我在这里趴一会儿。", "落地啦。等我揉揉小爪子。",
        "唔……吱吱缓一下就好。", "终于摸到地板啦。让我躺一小会儿。",
        "哎哟。没事没事，我先喘口气。"
    };

    private static readonly string[] Gentle =
    {
        "谢谢你呀，两只小脚都稳稳着地啦！", "咦，已经到了？你放得好轻呀。谢谢～",
        "谢谢你等我把小脚伸好。", "轻轻落地，连胡须都没抖一下！谢谢你～",
        "我刚想闭眼，你就把我接稳啦。谢谢！", "嘿嘿，尾巴也安稳着陆。谢谢你呀！",
        "谢谢你这么小心。来，击个爪！", "好舒服呀，像踩进了小窝里的棉花。",
        "谢谢你轻轻放下我。手也歇一歇吧。", "我站稳啦！送你一朵小红花，谢谢你。",
        "谢谢啦，刚才那一下好温柔呀。", "一只脚，两只脚……好啦！谢谢你等我。",
        "谢谢你的顺风车，吱吱平安到站～", "悄悄落地成功！谢谢你配合我，嘻嘻。",
        "你还给我的小尾巴留了位置，谢谢呀！", "连耳朵都没晃，太稳啦！谢谢你。",
        "谢谢你呀，给你一个小小的拥抱。", "我都准备好打滚了，结果站得稳稳的！谢谢～",
        "你放得这么轻，我也轻轻说声谢谢。", "谢谢你送我下来。换我陪你一会儿吧！",
        "小爪子刚好踩到地。谢谢你接住我！", "谢谢你，我的小屁股今天放假啦！",
        "谢谢啦！这么轻，差点以为自己会飞了。", "谢谢你对我这么温柔。对自己也要哦～"
    };
    internal string GentleLine() => Choose("gentle",Gentle);
    internal string Corner(Reminder kind) => kind == Reminder.Break
        ? Choose("cornerBreak",["该歇一歇啦，松松肩吧～","有空就站起来走两步呀！","眨眨眼，看看远处吧。","吱！别忘了伸个懒腰～","坐了好久啦，起来活动一下吧。","忙完这段，记得起来走走哦。","让眼睛也休息一会儿吧～","有个小空当？站起来伸伸腰！"])
        : Choose("cornerWater",["水杯在旁边吗？喝一口吧！","吱！到喝水时间啦～","趁这个空当，抿两口水吧。","记得给杯子续点水呀～","忙完这一段，喝点水吧！","来，和吱吱一起喝口水。","别让水杯等太久啦～","小小提醒，喝两口水呀！"]);
    internal string Accepted(Reminder kind) => kind == Reminder.Break
        ? Choose("yesBreak",["好耶！起来伸个懒腰吧～","走，咱们一起松松肩！","我看家，你去走走吧！","好呀，咱们都歇会儿～","去窗边看看吧，等你回来！","这就对啦，慢慢伸个腰～"])
        : Choose("yesWater",["好耶！记得慢慢喝～","干杯！我也喝一口。","带上杯子，出发！","好呀，小口小口喝～","我在这儿等你接水回来！","咕嘟咕嘟，喝水快乐！"]);

    internal string First(Reminder kind, int minutes)
    {
        string length = minutes == 60 ? "一个小时" : minutes % 60 == 0 ? $"{minutes / 60} 小时" : $"{minutes} 分钟";
        return string.Format(Choose("first" + kind, kind == Reminder.Break ? BreakFirst : WaterFirst), length);
    }

    internal string Urge(Reminder kind) => Line("urge", kind, Push);
    internal string Question(Reminder kind) => Line("ask", kind, Ask);
    internal string Farewell(Reminder kind) => Line("bye", kind, Bye);
    internal string PettedLine() => Choose("petted",Petted);
    internal string LiftLine(bool dizzy) => dizzy ? Choose("swayed",Swayed) : Choose("pickedUp",PickedUp);
    internal string LandedLine() => Choose("landed",Landed);

    private string Line(string key, Reminder kind, string[] source) =>
        string.Format(Choose(key, source), kind == Reminder.Break ? "休息一下" : "喝点水");

    private string Choose(string key, string[] source)
    {
        if (!seen.TryGetValue(key,out var used) || used is null || used.Count > source.Length ||
            used.Any(i => i < 0 || i >= source.Length) || used.Distinct().Count() != used.Count)
            used = seen[key] = new();
        int previous = used.Count == 0 ? -1 : used[^1];
        if (used.Count == source.Length) used.Clear();
        var pool = Enumerable.Range(0,source.Length)
            .Where(i => !used.Contains(i) && (source.Length == 1 || i != previous)).ToArray();
        int index = pool[Random.Shared.Next(pool.Length)];
        used.Add(index);
        SaveHistory();
        return source[index];
    }
}
