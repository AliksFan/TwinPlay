# TwinPlay 房间中转

服务通过同一个 TLS 端点提供房间号目录和房间连接转发。房主和客机都主动连接服务。播放、房间权限和成员恢复由 TwinPlay 客户端负责。

## 客户端配置

在 `TwinPlay.exe` 同目录创建 `TwinPlay.relay.conf`。同一房间的参与者使用同一个中转实例。以下为通用样例。

```ini
host=relay.example.invalid
port=443
```

正式域名默认使用 Windows 信任的证书和域名匹配。使用未加入 Windows 信任的专用服务证书时，在各台设备上通过已验证的渠道分发配置，并加一行 `cert-sha256=`，值为当前 TLS 叶证书 DER 的 64 位十六进制 SHA-256。此模式以该指纹作为服务器身份，仍检查证书有效期。换证时要同步更换各端指纹。邀请的 `TPR1.` 前缀后只有房间标识和入房口令。请单独向参与者提供中转配置，避免将可用的邀请公开发布。

在服务器上可通过 `openssl x509 -in /etc/twinplay-relay/fullchain.pem -outform DER | openssl dgst -sha256` 取叶证书指纹。两段 TLS 分别在中转服务终止，房间主机和客机都需信任该服务的运营者。

隔离进程也可设置 `TWINPLAY_RELAY_HOST`、`TWINPLAY_RELAY_PORT` 和可选的 `TWINPLAY_RELAY_CERT_SHA256`。使用任一个中转环境变量时，整个进程使用环境变量配置。端口缺省为 `443`。

## 集成接口

`src/RelayTransport.cs` 由现有构建脚本自动编译。两个类型都位于 `TwinPlay` 命名空间。

- `RelayHostTransport.Open(Action<Stream> accept, Action<string> status)` 在工作线程调用，首次登记成功才返回。`Invitation` 此后固定。`accept` 在后台线程收到每位客机自己的双向连接，回调应尽快返回，可直接将连接转交工作线程。回调可并发触发。`status` 可为空，提供给连接状态提示，回调可由后台线程触发。
- `RelayHostTransport.OpenWithRoomCode(Action<Stream> accept, Action<string> status, Func<byte[]> describeDirect)` 在工作线程调用，成功返回时 `RoomCode` 可用，格式为 8 位 ASCII 数字字符串，保留前导零。同一对象重新登记沿用编号。`describeDirect` 在首次登记和自动重登时同步调用，最多 4096 字节，`null` 视为空描述。回调须线程安全并尽快返回，只提供公开的直连候选及房间验证标识。候选格式和校验由客户端负责。
- `RelayTransport.ResolveRoomCode(string code)` 在工作线程仅查目录。输入可含复制产生的空白，格式不符抛 `RelayFailure.InvalidRoomCode`。返回 `RelayRoomInfo` 的 `Invitation` 和 `DirectDescriptor`。查号不占用成员名额，也不会触发房主 `accept`。选定后备中转时才调用 `RelayTransport.Connect(info.Invitation)`。目录失联由中转错误处理，失联期间已建立的客户端直连不依赖目录。
- `RelayTransport.IsInvitation(string value)` 判断 `TPR1.` 前缀。`RelayTransport.Connect(string invitation)` 在工作线程建立新的双向数据连接，握手失败抛出 `RelayTransportException`（`IOException` 的子类）。连接支持独立读写超时与一个读线程、一个写线程。房间握手完成后可按现有 `Network.ReadTimeout` 调整读超时。
- `RelayTransportException.Retryable` 区分临时网络故障、房间暂不可用、容量限制，以及已关闭房间、格式和身份等终止条件。客户端应限制客机重连总时长。服务收到房主正常关闭后会短期返回 `RelayFailure.Ended`，服务进程重启后则可能返回暂不可用。
- `Dispose` 关闭房主控制连接和管理的客机数据连接。短暂断线期间，控制连接会重试登记原邀请。若服务器进程重启，仍在运行的房主会重新登记原邀请，客机需要重新连接。客机成员身份由端到端房间握手校验。

### 0.1.0 目录协议

用同一个 TLS 端点和 `TPR1` 魔数，原 `REGISTER=1`、`JOIN=2`、`PAIR=3` 与控制帧保持兼容。下表字节数采用十进制。请求成功仍以 `OK=0` 起始，失败回复沿用 .30 状态码。

| 操作 | 魔数和操作字节后的请求字段 | 成功回复中 `OK` 后的字段 |
| --- | --- | --- |
| `REGISTER_CODE=4` | 房主随机口令 32 字节、客机口令 32 字节、预计房号 8 字节（首次登记用 8 个 NUL）、描述长度 2 字节（大端）、描述 | 房号 8 字节，随后继续原控制流 |
| `RESOLVE_CODE=5` | 房号 8 字节 | 房间 ID 32 字节、客机口令 32 字节、描述长度 2 字节（大端）、描述，随后关闭查询连接 |
| `REVOKE_CODE=6` | 房主随机口令 32 字节、客机口令 32 字节、房号 8 字节 | 空，随后关闭请求连接 |

房主在控制连接上发送 `END` 后，服务会撤销号码及活跃中转房间。若关闭时控制连接已断开，客户端会在独立连接上尝试撤销。异常退出或目录不可达时，目录在检测到控制连接失联后停止提供查询。失联期间查号返回暂不可用，持有原凭据的房主可重登原号。查询已经返回的凭据仍由实际直连握手或中转入房验证。

## Ubuntu 22.04 部署约定

服务入口为 `relay/server.py`，只使用 Python 3.10 标准库。部署时提供 PEM 证书（公有 CA 签发时包含完整链）和 PEM 私钥。

```sh
python3 relay/server.py --bind 0.0.0.0 --port 49443 \
  --cert /etc/twinplay-relay/fullchain.pem --key /etc/twinplay-relay/privkey.pem
```

通用的 systemd 配置见 `twinplay-relay.service`。默认示例使用 TCP 49443，客户端应填实际对外端口。让服务直接终止 TLS，或使用透明的 TCP 转发。中转协议通过 TLS 上的原始 TCP 传输。

### 安装、更新与撤回

1. 创建专用系统用户和同名组 `twinplay-relay`。让 `root` 持有代码和配置，让该组只读 PEM 文件。私钥建议用 `root:twinplay-relay` 和 `0640`，证书所在目录需要允许该组进入。
2. 把候选 `server.py` 放到 `/opt/twinplay-relay/releases/<版本>/`，比对源文件 SHA-256，并用候选版本的 `python3 -B server.py --help` 检查 Python 启动。创建 `current` 符号链接指向该版本目录。将 unit 安装到 `/etc/systemd/system/twinplay-relay.service`，核对监听参数和专用用户，再运行 `sudo systemctl daemon-reload` 和 `sudo systemctl enable --now twinplay-relay`。
3. 通过 `systemctl is-active twinplay-relay`、`journalctl -u twinplay-relay -n 30` 和两端使用同一实际配置的开房、入房核对服务。私有端点和 PEM 路径以部署机的配置为准，客户端 pin 取正在部署的叶证书。
4. 更新时保留上一版目录，把新提交按同样方式放入新目录。先创建临时链接 `current.next`，再用 `sudo mv -T /opt/twinplay-relay/current.next /opt/twinplay-relay/current` 替换，执行 `sudo systemctl restart twinplay-relay` 并复验。回退时将 `current.next` 指向上一版，重复替换和重启。只有 unit 内容有变时才需要重新 `daemon-reload`。彻底撤回可运行 `sudo systemctl disable --now twinplay-relay` 并收回该服务的入站规则。

默认允许 64 个房间和 512 个完成 TLS 握手的连接，单房间同时最多 16 位客机。每位中转客机占用两条独立数据连接。房主控制连接断开时，已接通的数据连接可继续工作，待接通的客机会收到断开。60 秒后释放该房间剩余连接。只要原房主进程仍在，控制连接恢复后即可重新登记相同邀请。服务重启会中断当前中转数据连接，客户端随后通过房主重新登记的邀请接回。

### 启用目录与回退

先在隔离 TLS 端点用 .30 客户端验证原邀请，再验证 0.1.0 查号、正式中转和服务重启后的原号恢复。示例 systemd unit 启用 `StateDirectory=twinplay-relay`，以 `0700` 保护状态目录，并将 `--room-code-db` 指向该目录中的 `room-codes.sqlite3`。部署前保留当前 unit 和发布目录，确认 TCP 49443 无活动连接后更新 unit，运行 `daemon-reload` 并重启。目录使用 Python 标准库 SQLite，每个数据库由一个中转服务实例使用。

数据库保留已发号码、房间 ID、客机口令的哈希和撤销状态，受服务状态目录权限保护。候选描述和实际邀请凭据在内存中。正常日志只记录监听及运行异常，不含房号。旧号码不会重新分配给其他房间。单个目录数据库最多签发 100 万个号码，到达上限后已有房主仍可重登。查号每分钟限制单个 IPv4 或 IPv6 /64 来源 60 次、全服务 600 次。首次分配相应限制为每来源 16 次、全服务 120 次。超限返回忙，现有中转流不经过这些配额。

回退到 .30 时恢复旧 `ExecStart` 与旧代码，保留原数据库文件和目录。.30 的房主和客机可继续使用原邀请。回退期间，0.1.0 的新开房与查号请求会收到协议拒绝，原 0.1.0 房主会继续尝试恢复登记。恢复 0.1.0 时复用同一个数据库，保留原有号码归属与撤销记录。切换版本时保留数据库及 SQLite 临时文件，避免拿旧数据库覆盖当前号码账本。

## 本机传输探针

在 Windows 上以临时目录运行 `tests/relay30/Run-TransportProbe.ps1 -OutputDirectory <临时目录>`。探针使用现有构建、Python 3.10+ 和 OpenSSL。可用 `-OpenSsl` 指定 OpenSSL 程序路径。探针启动独立的命令行进程，使用临时证书，并将结果写入 `transport-probe.txt`。检查内容包括证书拒绝、两房间与双客、双向 4,096 槽分集和 48 KiB JPEG、单客写阻塞、房主控制连接掉线、重新登记、待配对和结束房间的清理。

运行 `tests/relay31/Run-RoomCodeProbe.ps1 -OutputDirectory <临时目录>` 验证目录行为。该探针也接受 `-OpenSsl`，使用独立的房主、客机和服务命令行进程，以及临时证书与数据库。结果写入 `room-code-probe.txt`，覆盖查号隔离、活动房间和历史号码的碰撞、限流、房号恢复及撤销。传入 `-LegacyServer <.30 的 server.py 路径>` 可实际启动 .30 进程验回退与再升级。省略此参数时用目录关闭模式模拟协议回退。
