# Verdure.Assistant.Bumi

把 绿荫助手 的语音对话能力做成一个 **HTTP 服务**，跑在布米（Bumi）机器人本机上，音频设备直接用机器人的麦克风和喇叭，不经过运行程序的电脑声卡。外部程序（桌面端、网页、剧本脚本、定时任务）通过 RESTful 接口触发它说话。

和 [Verdure.Assistant.Api](../Verdure.Assistant.Api/README.md) 的关系：同样是"用 HTTP 控制助手"，区别只在于音频的去处。

| | Verdure.Assistant.Api | Verdure.Assistant.Bumi |
|---|---|---|
| 音频设备 | 运行程序的机器声卡（SoundFlow） | 布米机器人的麦克风/扬声器 |
| 机器人相关服务 | 显示屏、WiFi 配网、表情动作 | 拍照识图（`self.camera.*`）、运动（`self.robot.*`） |
| 典型部署 | 树莓派 / PC | 机器人本体（aarch64） |

## 前置条件

1. **官方 SDK 的原生库**：`libnoetix_bumi_c.so`，需要按
   [noetix_sdk_bumi_csharp](https://github.com/maker-community/noetix_sdk_bumi_csharp) 的说明在机器人上用 GCC 11 编译。
   本仓库不分发这个库。
2. **`config/dds.xml`**：取自官方 SDK 的 `official-sdk/config/dds.xml`。
3. 机器人已开机、DDS 可达（默认对端 `192.168.55.102`）。

## 本机（电脑）能做什么、不能做什么

原生库是 aarch64 Linux 的，所以在 Windows / x64 上：

- ✅ 服务能正常启动，`GET /`、`GET /api/voicechat/status` 与 `GET /api/robot/status` 都可用，方便调接口和前端。
- ❌ 任何真正碰音频的调用（`initialize` / `start`）会返回
  `500 ... Unable to load DLL 'noetix_bumi_c'`，这是预期行为，不是配置写错。
- ❌ `POST /api/robot/move` 会返回"运动控制器初始化失败：Unable to load DLL…"；拍照会返回"订阅摄像头失败"。

要听到声音、让机器人动，必须在机器人上跑。

## 本地运行

```bash
dotnet run --project src/Verdure.Assistant.Bumi
```

默认监听 `http://0.0.0.0:5031`（见 `appsettings.json` 的 `Urls`）。

## API

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/` | 服务自述与接口清单 |
| GET | `/api/voicechat/status` | 连接状态、当前状态机状态、聆听模式 |
| POST | `/api/voicechat/initialize` | 连上服务端（进程启动时若 `AutoStartVoiceChat` 为真已自动做过） |
| POST | `/api/voicechat/start` | 开始一轮语音对话 |
| POST | `/api/voicechat/stop` | 停止本轮语音对话 |
| POST | `/api/voicechat/toggle` | 在开始/停止之间切换 |
| POST | `/api/voicechat/send-text` | 让助手直接说一段文本，不动麦克风 |
| POST | `/api/voicechat/interrupt` | 打断当前说话 |
| POST | `/api/voicechat/auto-mode` | 开关自动对话模式 |
| POST | `/api/voicechat/disconnect` | 断开与服务端的连接 |
| GET | `/api/robot/status` | 运动状态（是否启用/模拟/移动/就绪、workmode）与摄像头帧计数 |
| GET | `/api/robot/gamepad` | 手柄实时快照：是否连接、轴/按键原始值、deadman、映射后的速度 |
| GET | `/api/robot/camera/snapshot` | 诊断用：直接返回一张当前画面（JPEG），不经过大模型 |
| POST | `/api/robot/move` | 手动测试行走：`{"direction":"forward","seconds":1,"speedPercent":50}` |
| POST | `/api/robot/stop` | 立刻停车，任何时候都可用 |

示例：

```bash
# 看一眼状态
curl http://192.168.55.1:5031/api/voicechat/status

# 让机器人说话（不经过麦克风）
curl -X POST http://192.168.55.1:5031/api/voicechat/send-text \
     -H "Content-Type: application/json" \
     -d '{"message":"用一句话介绍你自己"}'

# 开始收音对话，说完停下
curl -X POST http://192.168.55.1:5031/api/voicechat/start
curl -X POST http://192.168.55.1:5031/api/voicechat/stop

# 机器人与视觉（需要机器人、需要 Motion.Enabled=true）
curl http://192.168.55.1:5031/api/robot/status
curl -X POST http://192.168.55.1:5031/api/robot/move \
     -H "Content-Type: application/json" -d '{"direction":"forward","seconds":1,"speedPercent":30}'
curl -X POST http://192.168.55.1:5031/api/robot/stop
```

## 语音能做什么：MCP 工具

服务端大模型通过 WebSocket 的 `tools/list` / `tools/call` 调用下面这些工具，注册在 `BumiToolRegistrationService`：

| 工具 | 作用 |
|---|---|
| `self.camera.capture` | 拍一张照片（不分析），返回尺寸与时间 |
| `self.camera.take_photo` | 拍一张照片并交给识图接口回答 `question`（用户说"你看到了什么"时调用） |
| `self.robot.walk` | 走一小段或原地转身：`direction`（forward/backward/left/right/turn_left/turn_right）、`seconds`（1–3）、`speed_percent`（10–100） |
| `self.robot.action` | 做预设动作：`action` = swing（挥手/打招呼）、cheer（欢呼）、shake（握手）、tear（擦眼泪） |
| `self.robot.stop` | 立刻停车 |
| `self.robot.get_device_status` | 运动状态（是否启用、是否移动、workmode、最近错误） |

拍照用的是**脱敏视频流**（640×480 / 30 fps / YUYV422）：EDU 算力板机型上原始流是 0 帧，而且脱敏流的人脸已经打码，
所以能做"这是什么/桌上有什么"，**不能**做人脸识别。

识图接口**优先用服务端下发的**：连接建立后服务端在 MCP `initialize` 的
`params.capabilities.vision` 里给出 `url` 和会话级 `token`，`BumiToolRegistrationService` 收到后转给相机设备；
`BumiCamera:ExplainUrl` / `ExplainToken` 只是连上之前的兜底默认值。

### 实测：语音 → 拍照 → 识图 的三处坑（2026-11-30，api.tenclass.net）

1. 设备必须回 MCP `initialize` 的 **result**，否则服务端永远不发 `tools/list`，大模型根本不知道有工具。
2. `tools/list` 的响应**不能**带 `"nextCursor": null`：服务端会当成"还有下一页"无限重发，
   每发一次就把同一批工具再注册一遍，最后报 `Duplicate tool names` 并把 `tools/call` 的结果丢掉。
   没有下一页时要直接省略这个字段。
3. 识图请求的 `question` 字段**不能**带 `Content-Type`。.NET 的 `StringContent` 默认会加
   `text/plain; charset=utf-8`，服务端看到它只做"上传"，回 `{"success":true,"uuid":...}` 让服务端自己的模型再调
   `image_to_text`；去掉这个头才会直接返回 `{"success":true,"text":"..."}` 描述。

**行走还没在真机上验证过。** 速度指令只在运控处于走路模式（workmode 2）时才有意义；
如果状态接口里 `workMode` 是 30（失能）或其他值，`self.robot.walk` 不会让机器人动。
切换工作模式（`ControlCmd.Walk` 等预设动作）目前没有做，流程与风险见
[motion-test.md](https://github.com/maker-community/noetix_sdk_bumi_csharp/blob/main/docs/motion-test.md) 的 6.2、6.5 节。

### 实测：高层 `publish_cmd` 的速度指令不会让这台机器人迈步（2026-12-01）

按官方 `example_high.cpp` 的写法（`x = axes[1]`、`z = axes[0]`、`y = 0`，先发一次
`ControlCmd.Walk` 再持续发 `Default + 速度`）在机器人上实测：

| 指令 | workmode | 关节最大位移 |
|---|---|---|
| `x=0.20`（前进） | 2 | 0.028–0.066 rad（约 2–4°，只是站立平衡的微调） |
| `z=±0.30`（转身） | 2 | 0.04–0.07 rad，肉眼可见轻微晃动 |
| `ControlCmd.Swing`（挥手） | 2 → 8 → 2 | 1.7 rad |

也就是说：**高层接口收到了速度，也只是"重心微调"，不会迈步**。官方示例
`examples/cpp/example_policy.cpp` 里的行走是用 **`LowController` + ONNX 策略**
（`policy/policy.onnx`，注释里叫 WALK ONNX）自己算关节目标实现的，不是高层速度指令。

本服务用不了那条路的直接原因：`HighController` 与 `LowController` **不能链接进同一个库**
（全局符号重复），而语音服务所在的 `libnoetix_bumi_c.so` 已经同时包含 media + high。

要让机器人真的走，需要**单独的 walker 进程**（low 库 + `policy.onnx`），语音服务通过
stdin / 本地 socket / HTTP 把速度传给它。这属于新工程，且必须在真机上调参与安全验证。


## 配置

`appsettings.json` 中与机器人相关的部分：

```json
{
  "Urls": "http://0.0.0.0:5031",
  "AutoStartVoiceChat": true,
  "AutoConversationMode": true,
  "Bumi": {
    "DdsConfigPath": "config/dds.xml",
    "Volume": 120,
    "OutputGainDb": -6,
    "HighPassHz": 250,
    "PlaybackFrameMs": 20,
    "MuteBuiltInAgent": true,
    "MuteAudioCue": true,
    "RestoreOnExit": true
  },

  "BumiCamera": {
    "Enabled": true,
    "JpegQuality": 80,
    "FrameTimeoutMs": 3000,
    "ExplainUrl": "http://api.xiaozhi.me/vision/explain",
    "ExplainToken": ""
  },

  "BumiMotion": {
    "Enabled": false,
    "DryRun": false,
    "MaxLinear": 0.25,
    "MaxTurn": 0.35,
    "MaxDurationSeconds": 1.5,
    "MaxHoldSeconds": 10,
    "PublishHz": 100,
    "Gamepad": {
      "Enabled": false,
      "MonitorOnly": false,
      "DevicePath": "/dev/input/js0",
      "DeadmanButton": 5,
      "ForwardAxis": 1,
      "StrafeAxis": 0,
      "TurnAxis": 3,
      "Deadzone": 0.15,
      "MaxLinear": 0.2
    }
  }
}
```

- `AutoConversationMode`：`true` 时 `listen` 下发 `mode: "auto"`，由服务端判断一句话说完。
  机器人没有"松开按钮结束说话"这个动作，设成 `false` 会让会话一直停在聆听状态，服务端最终关闭连接。
- `WakeWordStart`：`true`（默认）时，机器人被「你好布米」语音唤醒会启动一轮对话；
  设成 `false` 则只能由外部调用 `/api/voicechat/start` 启动。
- `WakeCueEnabled`：`true`（默认）时唤醒后先播一声提示音，让用户知道唤醒被听到了；
  放完才开始上行，避免提示音被机器人自己的麦克风收进去当成用户的话。
- `WakeCueFile`：可选，指向自定义提示音的 WAV；不填就用内置的那段（`Assets/wake-cue.wav`，
  由 `bing.mp3` 转成 16 kHz 单声道 16-bit PCM 后嵌入程序）。自定义文件必须也是
  **16 kHz / 单声道 / 16-bit PCM**，不符合只会打一条告警并回退到内置音，不影响唤醒。
- `MuteBuiltInAgent` / `MuteAudioCue`：只关内置智能体的**输出**和提示音，**不动**麦克风到智能体的输入通道。
  关掉那个输入会连扬声器一起停掉且无法恢复（路线 A 的实测结论，见
  [voice-assistant.md](https://github.com/maker-community/noetix_sdk_bumi_csharp/blob/main/docs/voice-assistant.md)）。
- `RestoreOnExit`：进程退出时把改过的开关恢复原值，**建议保持开启**，否则机器人可能停在静音状态。
- `Urls` / 监听地址见上文；`Volume`（0–200）、`OutputGainDb`、`HighPassHz`：真机实测结果，2 声道 / 16 kHz 且
  250 Hz 高通 + −6 dB 时机身小喇叭最干净；音量 120 是折中值。
- `InputGainDb`：采集增益，默认 +18 dB。机器人头顶麦克风远场电平很低（1–2 m 约 −34 dBFS），
  不加增益服务端识别不出来。近距离大声说话时峰值会接近满幅，必要时调到 +12 dB。
- `BumiCamera`：`Enabled` 控制是否订阅摄像头；`JpegQuality` 是 JPEG 质量；`ExplainUrl` / `ExplainToken`
  是识图接口（默认小智的 `http://api.xiaozhi.me/vision/explain`，无需令牌）。只有用户请求拍照时才复制一帧，
  平时不占用额外 CPU。
- `BumiMotion`：**默认关闭**。只有把 `Enabled` 改成 `true` 并重启服务，语音、手柄和 `/api/robot/move`
  才会真正发运动指令；关闭时工具照常注册，但只回复"运动已禁用"。
  `DryRun: true` 是**模拟模式**：SDK 完全不碰，工具照常返回成功并打日志（`（模拟）运动指令 x=… y=… z=…`），
  用来验证"语音 → 大模型 → 工具"这条链路到底发了什么。
  `MaxLinear` / `MaxTurn` / `MaxDurationSeconds` / `MaxHoldSeconds` 在代码里还有硬上限
  （0.5 / 0.6 / 3 秒 / 30 秒），配置写大也不会越界。`Gamepad.Enabled` 打开后才启用手柄，
  轴号请先用 `jstest --event /dev/input/js0` 核对再改；deadman 键松开即停。
- `SettleMs`：停车后继续发零速度的时间（默认 1500 ms）。断联/松手时靠它让步态收住站定，
  **不是**把机器人切到失能。`ActionPreDelayMs` / `ActionLockoutMs` / `ActionCooldownMs`：
  动作下发前的预流时间、动作期间锁住摇杆的时间、两次动作的最小间隔。

### 手柄：先监听，再驱动

`BumiMotion:Gamepad:Enabled=true` 后，**即使 `BumiMotion:Enabled=false` 也会读取手柄**，
只是不进驱动分支。此时可以用 `Gamepad:MonitorOnly=true` 明确"只听不驱"，并配合：

```bash
curl http://192.168.55.1:5031/api/robot/gamepad
```

日志里会打印原始值与映射结果（按键变化立即打印，摇杆 250 ms 节流、变化超过阈值才打印）：

```text
手柄按键 RB（#5）按下
手柄摇杆 LX=0 LY=-32767 LT=32767 RX=0 RY=0 RT=-32767 DX=0 DY=0 | 使能键 5 RB=按住 | 映射 x=0.20 y=0.00 z=0.00（监听模式，不驱动）
```

**实测这台 Xbox 手柄（xone 驱动，`Microsoft Xbox Controller`）的轴号**：

| 轴 | 含义 | 静止值 |
|---|---|---|
| 0 | 左摇杆 X | 0 |
| 1 | 左摇杆 Y（向上为负） | 0 |
| 2 | LT 扳机 | 32767 |
| 3 | 右摇杆 X | 0 |
| 4 | 右摇杆 Y | 0 |
| 5 | RT 扳机 | -32767 |
| 6/7 | 十字键 X/Y | 0 |

按键 0–3 = A/B/X/Y，4 = LB，5 = RB（默认 deadman），6 = Back，7 = Start，8 = Guide。
所以默认映射是 `ForwardAxis=1`、`StrafeAxis=0`、`TurnAxis=3`；扳机（2/5）不要映射，
它们静止时在极值上，误配会让机器人一直动。

### RB + A/B/X/Y：组合键触发动作

按住 **RB**（deadman）的同时**点按** A/B/X/Y，触发对应的出厂预设动作：

| 组合 | 默认动作 | 实测 workmode |
|---|---|---|
| RB + A | `swing` 挥手/打招呼 | 2 → 8 → 2 |
| RB + B | `cheer` 欢呼 | 2 → 10 → 2 |
| RB + X | `shake` 握手 | 2 → 9 → 2 |
| RB + Y | 未绑定（留空，避免误触发高风险动作） | — |

触发条件（缺一不可）：

1. deadman（RB）按住；
2. 摇杆基本回中（|x|,|y|,|z| ≤ 0.05）——避免边走边摆手；
3. 按键是**刚按下**的那一下（按住不会反复触发）；
4. 距上次动作超过 `ActionCooldownMs`（默认 3 秒）。

触发后 `ActionLockoutMs`（默认 6 秒）内忽略摇杆，让动作完整做完；动作在连续的 `Default` 流里
**发一次**，随后继续发 `Default` 直到动作自行结束（官方语义）。

只开放四个上身预设：`swing` / `cheer` / `shake` / `tear`（擦眼泪）。**刻意不开放**舞蹈、倒地起身、
示教，以及 `ControlCmd.Start` —— 后者在 workmode ≠ 30 时是"使能开关"，会把机器人当场失能。

想换键位就改 `BumiMotion:Gamepad:Actions`（键名可以是 `A`/`B`/`X`/`Y`/`LB`/`RB` 或按键号）：

```json
"Actions": { "A": "swing", "B": "cheer", "X": "shake", "Y": "tear" }
```

### 手柄断联保护

| 情况 | 行为 |
|---|---|
| 接收器掉线、手柄关机、读事件出错 | 立即 `StopAndSettle`：清掉速度与排队动作，继续发 `SettleMs`（默认 1.5 秒）零速度 `Default`，让步态收住站定 |
| 1 秒内没有任何事件 | 同上（掉线时既没有 EOF 也没有按键，只能靠超时判断） |
| 重连 | 需要**重新按住 RB** 才会再驱动（重连后按键状态从"全松开"开始，必须重新按下） |
| 服务正常停止 | `Stop()`，不发整定脉冲（systemd 停服务时机器人本来就该被人工接管） |

**"站定"不是 workmode 30（失能）。** 失能会让关节松开、机器人直接瘫倒；这里只是让走路步态收到零速度、
原地站住。软件不会自动发 `Start` 去"恢复"，因为那个指令是切换语义，方向搞错就是瘫倒。

## 安全（让机器人动之前先读）

- 运动默认关闭。打开前确认机器人**系好安全带（吊架/安全绳）、周围清空、手边有急停**。
- 每条语音指令最多 3 秒、速度有硬上限，到点自动发零速度；`POST /api/robot/stop` 任何时候都能停。
- 手柄必须按住 deadman 键才动；松开、接收器掉线或 1 秒没有数据都会立刻停并零速站定。
- 组合键（RB+A/B/X/Y）只在摇杆回中时响应，且动作执行期间锁住摇杆。
- 只开放四个上身预设动作；舞蹈、倒地起身、示教与 `ControlCmd.Start` 都不在允许列表里。
- 运控进入保护模式（workmode 26）或失能（30）时，运动服务拒绝发动作并打告警；
  先检查姿态与安全绳，不要靠软件"恢复"。
- 只用 `HighController`（工厂步态 + 速度指令），没有用 `LowController` 直接控关节。
- 真机验证必须有人盯着做，参考
  [motion-test.md](https://github.com/maker-community/noetix_sdk_bumi_csharp/blob/main/docs/motion-test.md)
  的流程与安全要求。

## 部署到机器人

```bash
# 在开发机上打包（需要事先把 Noetix.Sdk.Bumi 放进 local-nuget/）
# 必须自包含：算力板通常只装了 Microsoft.NETCore.App，没有 ASP.NET Core 运行时。
dotnet publish src/Verdure.Assistant.Bumi -c Release -r linux-arm64 --self-contained true -o out/bumi-api

# 拷到机器人
scp -r out/bumi-api noetix@<robot>:/home/noetix/bumi-api
```

机器人上还需要补两样发布产物里没有的东西：

```bash
cd ~/bumi-api
mkdir -p config
cp /path/to/noetix_sdk_bumi/official-sdk/config/dds.xml config/   # 或改 DdsConfigPath 指向绝对路径
export LD_LIBRARY_PATH=/path/to/noetix_sdk_bumi_csharp/native/build:$LD_LIBRARY_PATH
dotnet Verdure.Assistant.Bumi.dll
```

systemd 单元示例：

```ini
[Unit]
Description=Verdure Assistant - Bumi voice API
After=network-online.target

[Service]
WorkingDirectory=/home/noetix/bumi-api
Environment=LD_LIBRARY_PATH=/home/noetix/native/build
ExecStart=/usr/bin/dotnet /home/noetix/bumi-api/Verdure.Assistant.Bumi.dll
Restart=on-failure

[Install]
WantedBy=multi-user.target
```

### 作为开机自启服务（推荐）

发布产物里已经带了可直接使用的单元文件和安装脚本：

```bash
# 1) 按机器人上的实际路径修改单元文件里的两处路径
vim ~/bumi-api/deploy/verdure-assistant-bumi.service

# 2) 安装并启动（需要 sudo）
sudo bash ~/bumi-api/deploy/install-systemd.sh

# 3) 之后
systemctl status verdure-assistant-bumi
journalctl -u verdure-assistant-bumi -f
```

服务用 `Type=notify`（程序里调了 `UseSystemd()`），systemd 会等 HTTP 端口就绪才算启动完成。
几点设计说明：

- **开机时网络/DDS 可能还没好**：单元里的 `ExecStartPre` 会先等运控板（`192.168.55.102`）可达再启动，
  最多等 60 秒；语音初始化失败还会按 5s、10s…最多 60s 退避重试，服务本身保持可访问。
  这一条是实测补上的：网段未就绪时建立 DDS 订阅，服务日志一切正常，但**唤醒词完全没有反应**。
- **停止服务会走 SIGTERM**，程序在退出时恢复 `agent→喇叭`、提示音和音量开关；`TimeoutStopSec=30`
  留足时间。**不要用 `kill -9`**，否则机器人会停留在静音状态。
- **唤醒词**：服务起来后不需要任何操作，说「你好布米」即可开始对话（`WakeWordStart`）。
- 设备 ID 由设备标识推导并持久化，绑定一次后重启不会变（见 `ClientId` 的处理）。


## 说明

- **上行必须严格 60 ms 一帧**。机器人 DDS 回调每次只给 160 样本（10 ms），而 Opus 编码器要求 960 样本，
  长度不符时它会补零或截断，结果是"10 ms 语音 + 50 ms 静音"的碎片，服务端完全识别不出来。
  `BumiAudioRecorder` 因此先缓冲、凑满整帧再交出去。
- **播放要先攒 300 ms 前导缓冲**。TTS 帧是网络突发到达的，边到边放会被抖动切成断续；
  时间戳也必须跨句单调递增，否则原生播放侧会以为是回退。
- **唤醒词直接用机器人自带的「你好布米」**，不需要关键词模型文件。原理：路线 A 只静音了
  agent→speaker，麦克风到智能体的输入仍然开着，所以厂商智能体的唤醒检测照常工作，只是它自己不出声；
  我们订阅 `MediaController.SubscribeSystemStatus`，收到
  `WorkStatus.Wakeuped` + `StatusChangeReason.AudioWakeuped` 时启动自己的对话。
  这**不依赖** `Microsoft.CognitiveServices.Speech` 的本地 KWS——仓库里现有的
  `keyword_xiaodian.table` / `keyword_cortana.table` 内置的关键词是「小电」和「Cortana」，
  不是「布米」，而且只能由 Azure Speech Studio 云端生成，所以发布产物里不包含 `ModelFiles`。
  因此 `appsettings.json` 里把 `EnableLocalKeywordSpotting` 设成 `false`，启动时不再去找模型文件、
  也不会再报"找不到关键词模型文件"。
- 服务端返回的 `tts` 音频按 16 kHz 解码播放，即使它声明 `sample_rate: 24000`——Opus 自带采样率，
  不需要重采样。
- `send-text` 依赖官方协议的 `listen state=detect`，服务端目前只把它当唤醒词上报，
  对任意文本不一定有回应；要稳定"让机器人说指定的话"需要本地 TTS。
- **拍照的 JPEG 编码用 SkiaSharp**（Linux 原生资产）。机器人上如果 `libSkiaSharp.so` 加载失败，
  拍照会报"订阅摄像头失败 / JPEG 编码失败"，语音对话不受影响；必要时换
  `SkiaSharp.NativeAssets.Linux.NoDependencies`（不需要 fontconfig）再发布。
- **运动与媒体在同一个进程里**：`libnoetix_bumi_c.so` 里同时编了 `high.cpp` 与 `media.cpp`，
  所以 `HighController`（运动）和 `MediaController`（音频/视频）可以共存；`LowController` 在另一个库里，
  本服务不使用。
- 本项目只是替换音频设备，语音协议、状态机、打断逻辑都在 `Verdure.Assistant.Core`。
