# 实时语音轻量语义判停：文本三态加 audio.cpp smart_turn 可选

**VAD 静音边界与追加静音走完后不再固定等 3s 组装窗：文本按三态判停（Closed/Statement 立即提交，Incomplete 只等短确认窗，强续说信号才等长窗）；audio.cpp 原生 `smart_turn` 检测到才启用，缺失/超时/失败退回纯文本。仍不引入额外 ONNX 运行时。**

## 缺口

ADR 0117 第 4/10 条把语义判停推到 M4，并要求优先复用 audio.cpp 自带离线 `smart_turn`。M1 上线后真实日志显示 `commit_wait_ms=3800` 频繁出现（43 轮样本的 P50/P90/max 均为 3800ms，`premature_commit` 13 轮）：陈述句、无标点口语句被 3000ms 的 `UtteranceJoinGapMs` join 窗口整段卡住，而此前 VAD 静音边界加追加静音已静了约 1.2s，等的是重复的干等。用户接受引入轻量语义判停。

## 决定

1. **文本侧语义判停策略 `TurnEndingPolicy`**：纯函数、无 IO、无状态，放 Core。Closed（问句/结构闭合）与 Statement（带终止标点的陈述）立即提交；Incomplete 仅在有强续说信号（半句尾、续接词、末尾逗号顿号、列举未完）时等长窗（默认 1600ms），否则只等短确认窗（默认 700ms）；不再固定等 3000ms。`UtteranceJoinGapMs` 保留为总开关/上限（0 关闭组装与续说等待，回到静音到点即提交）。空文本、噪声/附和、超短文本由调用方先行处理。

2. **音频侧可选语义模型**：audio.cpp 原生 `smart_turn`（`audiocpp_cli --task turn --family smart_turn`，取最近 8s 的 16k mono PCM16LE，CLI 输出 `custom_schema_output.data.complete/probability`），零新增 ONNX 运行时。仅在定位到 CLI 与 smart-turn gguf 时启用；未安装、超时、取消或解析失败一律返回 Unknown 回退文本策略，不抛异常、不阻塞主链路。判定与 ASR 并行启动，提交后最多再等 500ms 结果（超时即撤掉检测返回 Unknown），单次检测默认超时 2500ms（检测器兜底 4s）。

3. **语义结果与文本冲突的默认口径**（阈值 0.6，默认信模型判定；结论与概率相悖视为低置信，交回文本续说信号兜底）：文本已闭合但模型有把握判未完成 → 至多等 400ms 回接窗；文本未闭合时模型判完成 → 立即提交；模型判未完成 → 扩展窗 1500ms（有强续说信号时仍 1600ms）。任何等待硬上限 2000ms，最终仍由 `VadMaxSpeechMs` 兜底。

4. **修订 ADR 0117 第 10 条**：语义判停在 M1 后即启用上述轻量方案，不再等到 M4；仍坚持零额外 ONNX 运行时，独立 ONNX Smart Turn 仍需另立 ADR 打破基线。ADR 0117 原文不改写，以本条为准。

## 为什么不选

- **直接上独立 ONNX Smart Turn**：多一套运行时、原生库、随包模型与许可，打破 ADR 0117 的零 ONNX 基线；文本三态已覆盖大部分无标点陈述，模型作为可选增强即可。
- **继续固定 3000ms 组装窗**：实测 3800ms 的提交等待是体感延迟主因，多等的收益小于拖慢每一轮常用指令的代价。
- **完全不等待（静音到点即提交）**：中文口语半句（"因为……"、"我觉得还行，但是……"）会在停顿处被截断，需保留强续说信号的长窗。
- **等 M4 再评估**：M1 日志已暴露问题，再等意味着后续阶段一直背着 3s 判停。

## 后果

- 模型未安装时只生效文本策略；本机 `D:\AI\UiharuModels\audio.cpp` 目前没有 smart-turn gguf，CLI 路径为静态实现，未实测真实推理。
- 需补 `smart-turn-v3.2-f32.gguf` 后在真机验证实际概率分布与阈值（默认 0.6 与低置信口径是否合适），并观察起进程判定耗时。
- 需补逐轮 `realtime turn_end` 日志（gen/action/reason/wait_ms/sem_complete/sem_prob），配合 `src/scripts/perf/realtime-metrics.py` 跟踪 `commit_wait_ms` 分位、action/reason 分布与过早提交比例；旧基线 `commit_wait_ms` P50/P90/max 均为 3800ms。
- 700/1600/1500/400/2000 毫秒为初值；未闭合陈述句提交更早，可能多几次提前提交，靠 `premature_commit` 与抢话指标监控。

## 验证

- 单元测试覆盖（Core/App）：`TurnEndingPolicy` 三态、强续说、语义三态、冲突口径与硬上限；`AudioCppSmartTurnDetector` 的 stdout 解析与 Unknown 回退；App 层实时会话判停、组装窗与代际过期。
- 真机 AEC 与判停延迟（`commit_wait_ms`、`premature_commit`、turn_end 分布）待补；模型补装后需真机复测。
