#:project ../src/PrivateChat.Agent.Core/PrivateChat.Agent.Core.csproj

// dotnet run --file tools/keyframe-budget.cs
// 离线比较快速线路重传压力下的关键帧额度。只调用规划器，不采屏、不联网、不修改被控端策略。
// 输出是编码前的预算和质量指令；真实字节数和恢复时间必须在有实际编码器的测试中再测。
using PrivateChat.Agent.Session;

Console.WriteLine("size,startKbps,lossPermille,targetKbps,normalBytes,cappedBytes,normalQuality,cappedQuality");
foreach (var (width, height) in new[] { (960, 540), (1280, 720), (1920, 1080) })
foreach (var start in new[] { 600, 1200, 2500 })
foreach (var loss in new[] { 0, 50, 100, 200 })
{
    var rate = new RealtimeRateController(100, 8000, start);
    // 先跑 6 秒稳定运动，每秒提供视频丢包反馈。然后等队列空闲，模拟对方请求完整关键帧。
    for (var second = 0; second < 6; second++)
    {
        var kbps = rate.TargetKbps;
        for (var i = 0; i < 20; i++)
        {
            var now = second * 1000 + i * 50;
            rate.OnSent((uint)now, kbps * 50 / 8, now);
        }
        rate.OnReceiverReport(loss, kbps * (1000 - loss) / 1000, 30, 200, (second + 1) * 1000);
    }
    var planner = new QualityPlanner(width, height, 70);
    var normal = rate.ChangeBudget(6500, sustained: false, frameMs: 50);
    // 候选策略仅在丢包至少 5% 时将突发上限压到 150 ms，和当前无缓冲积压的策略对照。
    var capped = loss >= 50 ? Math.Min(normal, rate.TargetKbps * 150 / 8) : normal;
    int Plan(int budget) => planner.Plan([], 0, key: true, sustained: false, changeBudget: budget, credit: rate.Credit(6500));
    Console.WriteLine($"{width}x{height},{start},{loss},{rate.TargetKbps},{normal},{capped},{Plan(normal)},{Plan(capped)}");
}
