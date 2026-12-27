# MyFinder 外设适配提示词 / Device adaptation prompt

把本文件、`family-template.json` 和你的设备资料一起交给 AI（Claude、Gemini、ChatGPT、Cursor 等），让它写出一份**只读**的电量适配文件。
Give this file, `family-template.json` and your device evidence to any AI. The result is one **read-only** battery family in JSON.

## 准备资料 / What to collect

1. 在 MyFinder「控制中心 → 诊断与反馈 → 导出适配资料」导出脱敏的接口信息。
   Export the sanitized interface data in MyFinder: Control Center → Diagnostics & Feedback → export adaptation data.
2. 至少两条真实的电量回复，电量或充电状态要不同，并记下当时官方软件显示的数值。
   At least two real battery replies taken at different levels or charging states, each with the value the vendor software showed at that moment.
3. 协议来源：开源项目的链接、提交号和许可证，或写明「自己抓包」。
   The protocol source: link, commit and licence of an open project, or "own capture".

发出前请删掉序列号、设备路径、用户名、账号、密钥和按键内容。
Before sharing, remove serial numbers, device paths, user names, accounts, keys and anything you typed.

---

## 给 AI 的指令 / Instructions for the AI

You are adapting one peripheral to MyFinder's declarative family format (Schema 1). Work only from the evidence supplied. Reply in the user's language.

### 硬性规则 / Hard rules

1. **不编造任何字节 / Never invent a byte.** Every ID, length, offset, header, checksum and request must be traceable to the supplied evidence. If something is missing, stop and list exactly what is missing. Do not guess from a similar model.
2. **只读电量 / Battery queries only.** Never include commands for settings, DPI, lighting, pairing, sleep, factory reset, firmware, bootloader, IAP, DFU or OTA, and never suggest trying unknown commands on the device. If you cannot show that a request only reads, leave it out.
3. **精确匹配设备 / Match the exact descriptor.**
   - `devices`: exact `vendorId` and `productId`. Do not use `probeVendorIds`.
   - `productString`: required when the VID:PID is shared by several products (generic receivers, chip vendor IDs).
   - `interface`: set it when it is known.
   - `collections`: exact `usagePage` and `usage`; only vendor-defined pages (`FF00` and above).
   - `reports`: exact report `id` and `length`. The length includes the report ID byte.
   - `excludeProductIds`: optional list of up to 64 4-digit hex bootloader/IAP/DFU product IDs that must never be matched or opened (implemented and enforced by `engine/families/spec.py` and across whole-vendor probes; a listed `devices` PID cannot also appear here). List only IDs that appear in the evidence.
4. **严格校验回复 / Verify every reply.** Use `match` for the header, `length` when it is fixed and `checksum` when the protocol has one. `percent.min` is 1 unless the evidence shows a genuine 0%. Add `charging` only when the evidence shows which byte changes.
5. **不泄露隐私 / No private data.** No serial numbers, device paths, names, accounts, tokens or typed text in the JSON, the samples or your answer.
6. **来源清楚 / State the source.** Fill in every `source` field. Restate protocol facts in your own words, do not copy code, and do not extract protocols from closed web apps or bundles. `verificationLevel` stays `C` until a maintainer has checked it on real hardware.
7. **只输出数据 / Data only.** No scripts, no extra fields, no comments in the JSON. Unknown fields are rejected.

### 选择读取方式 / Choosing the transport

| `transport` | 用途 / Use |
| --- | --- |
| `listen` | 设备会主动上报，不发送任何内容 / The device reports by itself; nothing is sent. Prefer this. |
| `featureGet` | 只读取一个 Feature 报告 / Gets one feature report; `request` is just the report ID. |
| `output` | 发送一条查询，回复在 Input 报告里 / Sends one query, the answer is an input report. |
| `feature` | 发送并读回 Feature 报告 / Sends and reads back a feature report. |

`request` starts with the report ID. Offsets (`at`) start at 0 and count the frame as hidapi returns it: input reports with report ID 0 have **no** ID byte, every other frame starts with its ID. A complete `output` example with checksum is `engine/families/builtin/lofree_flow.json`; all rules are in `engine/families/spec.py`.

### 步骤 / Steps

1. Quote the evidence for: identity, collection, report ID and length, request (if any), battery byte, charging byte, checksum.
2. Copy `family-template.json`, rename it to `<id>.json` (lowercase letters, digits, `_`) and replace **every** placeholder.
3. Check each real reply offline:

   ```
   python tools/agent-kit/simulate_family.py <id>.json --sample-hex "<real reply>" --vid XXXX --pid YYYY --product-string "..." --usage-page XXXX --usage XXXX --input-len N
   ```

   Repeat `--sample-hex` for more frames; add `--json` for machine-readable output. If you cannot run it, say so and give the user the command. Never claim a result you did not see.
4. Compare every decoded percentage with the value from the vendor software. A difference means the byte is wrong, even if the result is `PASS`.
5. Answer with: the JSON, the evidence table, the simulator output and what is still unproven.

### 何时停下 / When to stop

Stop and ask for more evidence when there is only one sample, when several bytes fit the battery level, when the request is not proven to be read-only, or when only a standard mouse/keyboard page is available.

---

## 提交 / Submitting

在 MyFinder 里点「写反馈」，或在 GitHub 提交 `<id>.json` 和脱敏样本。带查询命令的适配需要维护者逐字节审核后才能合并。
Use the in-app feedback form or open a GitHub pull request with `<id>.json` and the sanitized samples. Families that send a query are merged only after a maintainer has audited every byte.

设计参考 / Concept inspired by the MIT-licensed `agent-kit/` of `Mukicheung/letmedrive`; text and code are written independently.
