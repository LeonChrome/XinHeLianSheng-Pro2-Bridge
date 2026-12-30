namespace Y700Switch2V60Viiper;

public enum Pro2ConnectionPhase
{
    Offline, Scanning, Connecting, Initializing, Measuring, Ready, RateLimited, Disconnected
}

public sealed record Pro2ConnectionPresentation(string Badge, string Title, string Hint)
{
    // A previously accepted rate cannot stand in for a fresh input report.
    public static bool CanStartVirtual(bool strict, bool live, bool rateAccepted, bool gameplayReady = false) =>
        !strict || live && gameplayReady;

    public static Pro2ConnectionPresentation Create(Pro2ConnectionPhase phase,
        bool transportConnected, bool virtualRunning, bool busy, bool reconnecting, bool gameplayReady = false,
        bool verifyingInputRate = false)
    {
        bool inputPhase = phase is Pro2ConnectionPhase.Ready or Pro2ConnectionPhase.RateLimited or
            Pro2ConnectionPhase.Measuring;
        if (!transportConnected && (inputPhase || phase == Pro2ConnectionPhase.Initializing))
            return new("连接已断开", "手柄连接已断开", "物理连接已中断，不能将旧状态显示为已连接。");
        if (transportConnected && !gameplayReady && (inputPhase || verifyingInputRate))
            return new("已连接 · 等待输入", "蓝牙已连接，等待手柄输入",
                virtualRunning ? "收到新的有效输入后会继续转发，无需等待测速。" :
                    "收到首帧有效输入即可响应，无需等待测速完成。");
        if (transportConnected && gameplayReady && (verifyingInputRate || phase == Pro2ConnectionPhase.Measuring))
            return virtualRunning
                ? new("游戏就绪 · 测速中", "可以游玩，正在后台测速", "按真实输入速率转发，不补帧。")
                : new("输入可用 · 测速中", "已收到手柄输入，正在后台测速", "虚拟手柄尚未就绪，进入游戏无需等待测速完成。");
        if (phase == Pro2ConnectionPhase.RateLimited)
            return virtualRunning
                ? new("可用 · 建议优化", "可以游玩，建议优化蓝牙", "按真实输入速率转发，不补帧。下方可查看优化建议。")
                : new("可用 · 建议优化", "手柄输入可用，建议优化蓝牙", "无需等待提速即可进入游戏。");
        if (phase == Pro2ConnectionPhase.Ready)
            return virtualRunning
                ? new("游戏就绪", "已连接，开始游戏吧", "切换兼容模式无需重新配对手柄。")
                : new("手柄已连接", "已收到手柄输入", "虚拟手柄尚未就绪。");
        if (transportConnected || phase == Pro2ConnectionPhase.Initializing)
            return new("蓝牙已连接 · 初始化", "蓝牙已连接", "正在初始化手柄和订阅 FD2 输入，请稍候。");
        if (phase == Pro2ConnectionPhase.Connecting)
            return new("正在建立连接", "已找到 Pro2，正在连接", "发现广播不等于已建链，正在等待 GATT 服务。");
        if (phase == Pro2ConnectionPhase.Scanning || reconnecting)
            return new("正在搜索", "正在寻找你的 Pro2", "请唤醒手柄并开启配对广播。");
        if (phase == Pro2ConnectionPhase.Disconnected)
            return new("连接已断开", "手柄连接已断开", "系统报告连接断开；开启自动重连后会继续寻找。");
        return busy ? new("处理中", "正在处理，请稍候", "正在处理当前操作。") :
            new("待连接", "连接 Pro2", "按住配对键，指示灯滚动后点击连接。");
    }
}
