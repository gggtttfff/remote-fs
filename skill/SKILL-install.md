---
name: remote-fs-install
description: 安装 remote-fs 客户端与服务器端 Agent。一行安装脚本、接入 MCP 客户端、在 Linux 服务器上部署备用端口 Agent、验签与 allowedRoots 配置、装完自检与排错。触发词：安装 remote-fs、装 remote-fs、部署 agent、装 agent、备用端口、agentPort、listen --install-service、curl | sh、远程文件工具怎么装。
---

# remote-fs 安装

remote-fs 分两半：**客户端**（跑在 AI 客户端所在机器，Windows 或 Linux/macOS）和**服务器端 Agent**（跑在目标 Linux 服务器上）。客户端不会自动往服务器下载 Agent，两边都要装。

## 1. 装客户端

Windows（PowerShell）：

```powershell
irm https://github.com/gggtttfff/remote-fs/releases/latest/download/remote-fs-install.ps1 | iex
```

Linux / macOS：

```bash
curl -fsSL https://github.com/gggtttfff/remote-fs/releases/latest/download/remote-fs-install.sh | sh
```

脚本装到 `~/.local/bin/remote-fs`（Windows 为 `~\.local\bin\remote-fs.exe`），并把该目录写进 PATH。装完新开终端生效。

不想用脚本就直接从 [Releases](https://github.com/gggtttfff/remote-fs/releases) 下对应平台的 zip，解压后把 `RemoteFs`（Windows 为 `RemoteFs.exe`）放进 PATH。

改目录或版本：`REMOTE_FS_INSTALL_DIR`、`REMOTE_FS_VERSION` 两个环境变量。

## 2. 接入 MCP 客户端

Windows 双击 `remote-fs.exe` 打开图形界面（`remote-fs gui`），在「主机」页签加主机、填允许访问的路径范围，勾「优先使用备用端口」并填端口，再点「生成 MCP 配置」复制片段。Linux/macOS 用 `remote-fs hosts add <别名>` 交互添加。

MCP 配置片段：

```json
{
  "mcpServers": {
    "remote-fs": {
      "command": "remote-fs",
      "args": ["serve"]
    }
  }
}
```

程序不会改客户端自己的配置文件，片段要自己合并。配置目录在 exe 同级的 `config/`，可用 `REMOTE_FS_HOME` 指到别处。

## 3. 在服务器上部署 Agent

Agent 就是 remote-fs 自己，放到目标 Linux 服务器上跑。

**第一步：放程序**

```bash
curl -fsSL https://github.com/gggtttfff/remote-fs/releases/latest/download/remote-fs-install.sh | sh
```

服务器要能访问 GitHub；不能访问就本地下好 zip 再传过去，解压后保证 `RemoteFs` 可执行。

**第二步：写配置**，放在程序旁边的 `config/config.json`：

```json
{
  "agentAllowedRoots": ["/var/www"],
  "agentListenPort": 43336
}
```

`agentAllowedRoots` 为空时拒绝监听，写服务器上真正要改的目录。

**第三步：先前台跑一次**确认正常：

```bash
remote-fs listen --port 43336
```

**第四步：注册成系统服务**（开机自启、进程退出自动拉起、替换程序文件自动重启；需要能写 `/etc/systemd/system`）：

```bash
remote-fs listen --install-service --port 43336
```

服务名 `remote-fs-agent`，只支持 Linux。改端口要重新执行一次 `--install-service`。

## 4. 客户端连上 Agent

主机配置里填端口和私钥路径：

```json
"agentPort": 43336,
"agentFirst": true
```

- `agentFirst: true`：文件操作不尝试 SSH，直接走备用端口。
- 不填 `agentFirst`：SSH 连不上时，10 分钟冷却期内自动改走备用端口；认证失败和指纹不符不切换。
- `privateKeyPath` 仍是原来那把 SSH 私钥。备用通道用同一把私钥签名，服务器用运行用户的 `~/.ssh/authorized_keys` 验签，不另配密钥。
- 上传下载只走 SSH，备用通道不传文件。

## 5. 装完自检

```bash
remote-fs version                # 客户端版本
remote-fs hosts list             # 主机读到了没有
remote-fs hosts fingerprint web1 # 记录指纹，让主机配置能做强校验
```

服务器上确认 Agent 在监听：

```bash
ss -ltnp | grep 43336
```

## 常见问题

| 现象 | 原因与处理 |
| --- | --- |
| 客户端连不上备用端口 | 服务器没跑 `listen`，或端口不是 `agentPort` 里写的那个；先在服务器本机 `ss -ltnp` 看 |
| Agent 起不来就退出 | `agentAllowedRoots` 为空时拒绝监听，先写配置 |
| 验签失败 | 服务器运行用户的 `~/.ssh/authorized_keys` 里没有客户端那把私钥的公钥 |
| `--install-service` 报错 | 需要 root 权限写 systemd 单元，只支持 Linux |
| 改了程序文件服务没起来 | systemd 的 path 单元会拉起新文件；确认 `remote-fs-agent.path` 已 enable |
| 备用通道传大文件失败 | 上传下载不走备用通道，用 SSH |

## 注意

- 备用通道没有 TLS，文件内容明文传输，能改 `agentAllowedRoots` 范围内的文件。把范围收窄。
- Agent 改文件时会用 chmod/chown 把原来的权限与属主补回去。
- 请求发出后没收到响应时**不会自动重发**，避免写操作重复执行。先确认服务器上的实际结果再决定重试。
