# Remote4K · Windows 远程控制教程

用 **Tailscale** 连接两台电脑，用 **RustDesk** 查看桌面、操作鼠标和键盘。两台电脑装好软件后，按下面三步操作。跨网连接无需自建服务器或设置路由器端口转发。

[下载 Tailscale（Windows）](https://tailscale.com/download/windows) · [下载 RustDesk（Windows）](https://github.com/rustdesk/rustdesk/releases/latest)

| 电脑 | 指哪一台 |
|---|---|
| **被控电脑** | 你想打开桌面的那台，例如家里的台式机 |
| **主控电脑** | 你现在拿来操作的那台，例如随身的笔记本 |

## 1. 两台电脑都安装

1. 安装 **Tailscale**。在任务栏右下角打开它，两台电脑用**同一个账号**登录，确认都已连接。
2. 安装 **RustDesk**。普通 64 位 Windows 电脑在下载页选 **Windows → x86-64 → MSI**，双击安装后打开。

## 2. 在被控电脑上设置

### 先复制 Tailscale IP

打开设备列表，找到被控电脑那一行，在 **Addresses** 列打开下拉菜单，点 **100.** 开头的 **IPv4** 地址即可复制。设备名称可在 Windows 的 **设置 → 系统 → 关于** 查看。[打开 Tailscale 设备列表](https://login.tailscale.com/admin/machines)

![图 1：在 Tailscale 的 Machines 列表定位被控电脑，再到 Addresses 列选择 IPv4 复制](docs/images/01-tailscale-copy-ip.png)

[截图来源：Tailscale 官方设备列表示例](https://tailscale.com/docs/features/access-control/device-management/how-to/filter)

### 再开启 RustDesk 直连

1. 在 RustDesk 打开 **设置 → 安全 → 解锁安全设置**，勾选 **允许 IP 直接访问**。端口保持 **21118**。
2. 在同一页的密码区启用 **固定密码**，设一个专用密码。

![图 2：RustDesk 设置页左侧选安全，右侧勾选允许 IP 直接访问](docs/images/02-rustdesk-direct-access.png)

[截图来源：RustDesk 官方 Wiki](https://github.com/rustdesk/rustdesk/wiki/FAQ#i-only-use-rustdesk-for-a-few-devices-on-my-local-network-with-no-internet-connectivity-can-i-still-use-rustdesk-with-direct-ip-access)

## 3. 在主控电脑上连接

在 RustDesk 右侧的连接框输入 **被控电脑的 IPv4 地址 + `:21118`**，点 **连接**，输入刚设置的固定密码。

例如，被控电脑的 IPv4 地址是 `100.100.123.123`，就填：

```text
100.100.123.123:21118
```

![图 3：在 RustDesk 右侧填写被控电脑的 Tailscale IP 和冒号后的 21118，再点连接](docs/images/03-rustdesk-enter-address.png)

[截图来源：RustDesk 官方客户端文档](https://rustdesk.com/docs/en/client/#usage)

**验收：** 看到桌面后试着移动鼠标。再让主控电脑连手机热点，重新连接一次。之后可以从 RustDesk 的 **最近访问过** 里打开这台电脑。

### 4K 怎么开

在被控电脑的 **Windows 设置 → 系统 → 显示** 中把分辨率设为 **3840 × 2160**。远控连上后，在 RustDesk 会话顶部的 **显示设置 → 分辨率** 核对这个数值。想按实际像素查看时，再选择 **原始尺寸**。被控电脑需要支持 4K 输出，实际流畅度取决于两端设备和网络。[Windows 分辨率设置](https://support.microsoft.com/en-us/windows/hardware/display-graphics/change-your-screen-resolution-and-layout-in-windows)

<details>
<summary>连不上，或者以后想无人值守？</summary>

| 看到的情况 | 检查哪里 |
|---|---|
| 一直连接超时 | 打开 Tailscale 设备列表确认两台在线，核对被控电脑的 `100.` 地址、RustDesk 的直连开关和端口。 |
| 弹出密码错误 | 在被控电脑的 RustDesk 安全设置里重新核对固定密码和密码验证选项。 |
| 在家能连，出门连不上 | 确认主控电脑换网后 Tailscale 仍已连接，被控电脑开机、联网且未休眠。 |
| 要在 Windows 重启后、尚未登录时连接 | 被控电脑上用 MSI 安装 RustDesk 并确认服务在运行，同时在 Tailscale 托盘菜单中开启 **Preferences → Run unattended**。 |

[查找 Tailscale 地址](https://tailscale.com/docs/concepts/ip-and-dns-addresses) · [Tailscale 无人值守](https://tailscale.com/docs/how-to/run-unattended) · [RustDesk 直连设置](https://rustdesk.com/docs/zh-cn/self-host/client-configuration/advanced-settings/#direct-server)

</details>

[Remote4K 客户端与配对服务的开发部署说明](docs/deployment.md)
