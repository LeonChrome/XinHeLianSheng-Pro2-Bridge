# PRO2 手柄助手 v4.4.0 Ultra

**[下载 v4.4.0 Ultra · Windows x64](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/PRO2ControllerAssistant-v4.4.0-win-x64.exe)** · [源码与构建依赖](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/PRO2ControllerAssistant-v4.4.0-source.zip)

适用于 Windows 10 2004 及以上版本和 Windows 11 x64。升级时先从托盘退出旧助手，再打开新版 EXE。旧版预设会保留，新增调校项默认关闭或设为 100%。

## HD 震动调校

在“震动”页展开“HD 震动调校”。左右握把各有四项设置，自动保存在当前模式的预设中。

- 低频和高频力度分别调节两种震动分量，范围 0–200%。
- 微小震动不明显时增加弱震补偿。打击感过重时增加强震柔化。两项默认均为 0%。
- 选中已连接的手柄编号，在对应输出模式下试震。左右低频和高频可单独测试，双侧扫频约 1.8 秒，可随时停止。
- “重置调校”只重置八项高级参数。“左右复位”恢复握把强度。总强度和两侧均为 100% 且高级参数为默认值时，原生 Pro2 震动数据块按原样传递。

本机 PS5 触觉音频采用与 Pro1 转换一致的对数音高编码。效果取决于游戏实际提供的反馈。Xbox 和蓝牙外发的 PS5 使用普通震动。不同手柄的实际震感仍需实机对照。

![左右握把独立调校与试震](https://raw.githubusercontent.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/pro2-v4.4.0/docs/images/v4.4-hd-rumble.png)

## 从 v4.0 升级还会看到

- 首页依次选择连接方式、手柄型号和使用设备。USB 输入可选本机电脑或蓝牙转发。无线默认在本机使用，双适配器用户可展开“双蓝牙”。
- Pro2 无线的“主机模式”放在首页，可在设置里调整闲置时间。启用后可能需要重新与 Switch 2 主机配对。
- 常规按键、背键与 C 键统一到“键位映射”。四种输出模式分别保存键位和震动预设。
- PS5 的 18 个常规按键都能映射触控板点击、轻触、四向滑动、顺时针或逆时针画圈。Pro2 可映射原生 GL、GR 和 C。
- 新增输入测试，方便逐只检查手柄。

[使用说明](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/pro2-v4.4.0/README.md) · [构建方法](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/pro2-v4.4.0/source/final-three-in-one/README.md) · [许可与依赖](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/pro2-v4.4.0/NOTICE.md)

完整构建仅供个人非商业使用。
