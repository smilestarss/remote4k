# Remote4K 开发与部署

[返回手动安装教程](../README.md)

一个给 Windows x64 用的远控安装入口。两台电脑运行同一个 `Remote4K.exe`，后台自动准备 Tailscale 和 RustDesk。用户通过邀请链接首次配对，主控设备获准后可以一键重连。两台电脑需要能联网。

## 用户操作

1. 被控电脑运行程序，点 **邀请我的另一台电脑**，把复制的链接发给主控电脑。
2. 主控电脑运行程序，再打开邀请链接，点 **打开 Remote4K**。也可以复制链接，回到程序点 **粘贴邀请**。
3. 被控电脑核对两端的数字，选择允许并记住设备。需要安装或配置组件时，接受 Windows 的管理员权限提示。提示适用于当前 Windows 账户具备管理员权限的电脑。
4. 后续在主控端选中设备，点 **连接我的电脑**。被控端可以在程序里点击 **撤销这台设备的权限**。

被控端关闭窗口后会留在托盘，并在用户登录 Windows 后自动启动。从托盘可打开窗口或关闭远控通道。已有 Tailscale 网络的机器在需要切换网络时会提示。已有 RustDesk 用作被控端时，经确认后会调整其服务地址、认证方式和直连设置。

### 分辨率

远程画面使用被控电脑的桌面分辨率。以 4K 使用时，先在 Windows 显示设置中把被控屏幕设为 **3840×2160**，再在 RustDesk 会话里确认实际分辨率。RustDesk 的原始显示、自动编解码和硬件加速可用于 4K 会话，实际流畅度取决于设备和网络。

## 目录

| 目录 | 用途 |
| --- | --- |
| `client/` | Windows 界面、组件安装、Tailscale 接入和远控通道 |
| `server/` | 配对 API、一次性注册密钥和回归测试 |
| `deploy/` | 专用 Tailscale 网络策略、HTTPS 和服务部署 |
| `scripts/` | 单文件 Windows 客户端构建 |
| `.github/workflows/` | 编译、测试和生成 GitHub Release 草稿 |

## 维护者部署

1. 准备一个专用于 Remote4K 的 Tailscale 网络，采用 [示例策略](../deploy/tailnet-policy.hujson)。用该策略替换此专用网络的默认全放通规则，并检查策略测试。创建能够为 `tag:remote4k` 签发一次性入网密钥的 Tailscale OAuth 客户端，授权 `auth_keys` 写权限。把其凭据保存在服务器上。
2. 将域名指到服务器。在 `deploy/` 复制 `.env.example` 为 `.env`，设置 `REMOTE4K_URL`、`TS_CLIENT_ID`、`TS_CLIENT_SECRET`，然后运行 `docker compose up -d`。Caddy 在 80/443 提供 HTTPS，访问服务的 `/health` 应返回 `{"ok":true}`。配对状态保存在 Docker 卷内。配对服务按单实例运行。
3. 在 Windows PowerShell 上运行下面的命令。构建依赖 Windows 自带的 .NET Framework 4.8 编译器，输出位于 `dist/`。

   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/build.ps1 -BrokerUrl https://remote.example.com
   ```

4. 上传本目录源码到 GitHub。把仓库变量 `REMOTE4K_URL` 设成已部署的 HTTPS 地址，推送形如 `v0.1.0` 的标签。工作流通过构建与测试后会生成 Release 草稿，附带 `Remote4K.exe` 和 `SHA256SUMS.txt`。

发布包里的配对服务地址在构建时确定。公开分发安装包前，请按网络的实际容量设置设备上限。服务端按设备授权开放通道，Tailscale 仅转发专用端口。RustDesk 直连限定本机回环访问，网络上由客户端通道做双方授权验证。主控端不需要输入 RustDesk 密码。兼容官方 RustDesk 时，本地进程以参数接收生成的随机凭据，建议使用受信任的 Windows 账户。

## 验证

运行 scripts/test-gateway.ps1 验证未经授权的连接被拒绝、已授权的连接双向转发、撤销后会话断开。

在 `server/` 运行 `npm test`，覆盖一次性邀请、同码确认、未批准拒绝入网、重启保留配对以及撤销授权。本机编译可用测试域名验证；发布前用部署后的真实服务，在两台全新 Windows x64 电脑上验证安装、首次配对、跨网视频和键鼠操作、登录 Windows 后重连、撤销断开和实际 4K 分辨率。

## 上游组件

[Tailscale Windows 安装与配置](https://tailscale.com/docs/install/windows/msi) · [一次性入网密钥](https://tailscale.com/docs/features/access-control/auth-keys) · [RustDesk 官方 Windows 安装包](https://github.com/rustdesk/rustdesk/releases/tag/1.5.4) · [RustDesk 命令行文档](https://github.com/rustdesk/rustdesk/wiki/FAQ#command-line)
