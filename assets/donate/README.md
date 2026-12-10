# 自愿赞赏二维码内置资源说明

本目录用于在编译构建时将维护者收款二维码静态内嵌到 `outputs/AtkMouseBattery.exe` 中（完全离线，不发起任何外部二维码网络请求）。

## 启用步骤

1. 将真实清晰的二维码 PNG 图片放入本目录（建议正方形 `320x320` ~ `512x512` 像素，单张不超过 `512 KB`）：
   - `assets/donate/wechat-qr.png`（微信赞赏码）
   - `assets/donate/alipay-qr.png`（支付宝收款码）
2. 编辑 `assets/donate/support-config.json`，将 `payeeHint` 填写为可核对的收款方昵称提示（例如 `"收款方核对：**帅"`；当 `payeeHint` 为空时，关于页仅显示“赞赏二维码暂未配置”而不渲染二维码）。
3. 重新运行构建与测试：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Build.ps1
```

## 注意事项

- 仅提交公开收款码 PNG 与脱敏后的 `payeeHint`；不要在本目录存放账号密码、密钥或私人隐私信息。
- `Build.ps1` 与 `tests\Run.ps1` 会自动将本目录中存在的 `support-config.json`（资源名 `SupportConfig`）、`wechat-qr.png`（`SupportWeChatQr`）和 `alipay-qr.png`（`SupportAlipayQr`）作为托管嵌入资源编入可执行文件，并记录到 `build-info.json`。
