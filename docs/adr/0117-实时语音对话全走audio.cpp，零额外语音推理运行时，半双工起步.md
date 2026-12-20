# 实时语音对话全走 audio.cpp，零额外语音推理运行时，半双工起步

**输入区麦克风长按进入实时语音对话：说话停顿即自动提交，回复边生成边出声。语音推理全部用本机 audio.cpp，不引第二套运行时；M1 半双工起步。**

## 缺口

仓库此前只有整段听写（`DictationService`）与整段朗读（`ReadAloudService`）：录音攒成 WAV 再识别、合成整段读完再播、每段现开输出设备。没有"边说边听、边生成边念、随时打断"的实时链路。

本机 audio.cpp 已自带所需能力，只是没启用：`qwen3_asr` 家族支持 `mode:"streaming"` 与 `/v1/audio/transcriptions/live`；`voxcpm1/2`、`pocket_tts` 等支持 `/v1/audio/speech` 的 `stream_format`；`firered_vad` 资产支持 `audiocpp_cli --task vad --mode streaming --audio -`；离线 `smart_turn` 资产在 spec 里。仓库侧则把 `AudioCppModelEntry.Mode` 恒置 offline、没有 live 转录客户端、TTS streaming 只有测试在用且请求体缺 `stream_format`、catalog 丢弃 `audio_tools/vad`、播放器无队列语义。

用户质疑再引一套 ONNX（Silero/Smart Turn）的必要性：那些能力 audio.cpp 已有，重复引入等于多一套推理运行时、原生库、随包模型与许可。

## 决定

1. **语音推理全走本机 audio.cpp**：server 提供 ASR/TTS，常驻 `audiocpp_cli` 子进程提供流式 VAD。**不引入 ONNX Runtime 与随包 ONNX 模型**；VAD 不可用时降级纯 C# 能量 + 频段检测（`EnergyVadDetector`，无模型、跨平台）。对话仍走现有会话 Agent 与 `SendAsMessageAsync`，唯一提交点是 `RealtimeVoiceSession.CommitAsync`。

2. **provider 范围：本地优先，远程可回退**（相对原方案"不回落在线 provider"的偏差，经用户确认）。流式 ASR/TTS 是 audio.cpp 专有扩展，远程 provider 没有 live 端点与 `stream_format`；本地缺模型或流式失败时，整段 ASR 与句子级 TTS 走 `AudioRouter` 里已配置的远程 provider。默认 `ProviderScope = LocalWithRemoteFallback`，可设 `Local` 只用本地。端到端语音链路默认不依赖网络，远程只在回退时出现。

3. **状态机与代际**：`Idle/Listening/Transcribing/Thinking/Speaking/Interrupted`，单调整数 generation 加每轮 CTS；提交/打断/退出自增 generation，过期异步结果一律丢弃。generation 是内存回调代际，不落盘、不替代消息身份与顺序对账。

4. **判停**：audio.cpp `firered_stream_vad`（阈值 0.5、静音边界 300 ms）+ 客户端追加静音（总 550 ms，三档 400/550/750）+ 20 s 硬提交 + 手动"立刻发送"；**不设语义判停模型**，partial 只做字幕不提交。M0 实测 qwen3-asr 无 partial，字幕走"正在听…"，final 才提交。

5. **流式协议**：ASR = `POST /v1/audio/transcriptions/live`（PCM 上行、SSE `transcript.text.done` 为唯一可提交 final），超时/失败回退整段；TTS = `/v1/audio/speech` 的 `stream_format:"sse"`（`voxcpm2` 覆盖 `retry_badcase=false`），不支持则句子级，逐句串行。

6. **模型集成**：按家族 spec 的 `modes` 把 TTS/ASR 注册为 `mode:"streaming"`（`AudioCppModelResolver.GetModelsForLaunch`，启动指纹纳入 Mode）；已验证 streaming 模式仍兼容离线听写/朗读；VAD 不写 server.json；实时要求 `MaxLoadedModels ≥ 2`。

7. **打断不裁剪历史**：取消走 `TurnDriver.Cancel → SettleInterruptedTurn`，按 ADR 0110 补存已生成内容（含思考）。**退出 ≠ 打断**：退出只停听与念，在跑的 Agent 轮照常落盘；打断才取消该轮。"只保留已播出正文"不做。

8. **M1 半双工**：播放期丢弃 VAD 事件，不采集复核；无 AEC（SoundFlow/miniaudio 不提供），M3 语音打断仅面向耳机（起音确认窗 280 ms + 本地短 ASR 文本重叠 ≥ 0.6 判回声），外放语音打断不做。

9. **互斥**：`RealtimeVoiceGate` 是无依赖占用标志，听写、热键、朗读、自动朗读查它；跨进程用 `ExclusiveFileLock` 持有 `realtime-voice.lock`（进程崩溃时系统自动放锁）；群壳/群成员/化身/以角色身份发送、正在生成/压缩时禁用实时（由 binding 的 `CanStartVoice` 判定）；工具审批不自动批、不语音批，只提示等待。

10. **语义判停在 M4 才评估**：优先 audio.cpp 自带离线 `smart_turn`；独立 ONNX Smart Turn 为最后选择，须另立 ADR 打破零 ONNX 基线。

## 为什么不选

- **ONNX Silero VAD / Smart Turn 作基线**：与 audio.cpp 已有能力重复，多一套运行时/原生库/模型与许可，且语义判停不是基线刚需。
- **在线 TTS/ASR 作主链路**：违背本地优先，取消与计费不可控；仅作回退。
- **只做切段整段识别**：首响应多付整段识别时间，仅保留为回退。
- **文本判停**：要等识别结果，中文口语无标点不可靠。
- **打断直接裁剪历史**：破坏 ADR 0110 与工具调用自洽。

## 后果

- 新增：live ASR 客户端与 chunked/SSE、VAD 子进程管理、流式 TTS 参数与超时、模型 Mode/VAD 定位、常驻输出会话、实时编排与 UI。
- 不改：`IAudioProvider`/`IAudioRecorder`/`IAudioPlayer` 与 `SoundFlowAudioRecorder`/`SoundFlowAudioPlayer` 主路径；听写/朗读/试听/`Speak` 只在实时激活时被闸门拒绝（默认 `blocked=null` 行为不变）。
- 延迟以四个指标持续度量；要 AEC、历史裁剪或语义判停独立 ONNX，另立 ADR。

## 验证

- M0 实测记录见 `docs/notes/实时语音M0实测记录.md`：0.9.8 server 上 live 端点存在、qwen3-asr 无 partial、streaming 兼容离线、静音触发 finalize 错误、TTS 输出 48 kHz。
- M1 验证：Core 纯逻辑测试与 App 层测试通过、服务边界架构测试通过、整个解决方案构建 0 错误；真机麦克风/打断体验待人工验收。
