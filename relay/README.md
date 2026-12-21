# TwinPlay 房间中转

服务通过同一个 TLS 端点提供房间号目录和房间连接转发。房主和客机都主动连接服务。播放、房间权限和成员恢复由 TwinPlay 客户端负责。

## 客户端配置

v0.4.0 标准包已内置公共中转，对所有人开放建房，无需授权码。使用该中转的房间共享容量与请求频率配额。同一房间的参与者使用同一个中转实例。v0.4.0 与 v0.3.0 使用房间协议 13，v0.2.0 使用协议 10。

使用自定义中转时，在 `TwinPlay.exe` 同目录创建 `TwinPlay.relay.conf`，例如：

```ini
host=relay.example.invalid
port=443
```

正式域名默认使用 Windows 信任的证书和域名匹配。使用未加入 Windows 信任的专用服务证书时，在各台设备上通过已验证的渠道分发配置，并加一行 `cert-sha256=`，值为当前 TLS 叶证书 DER 的 64 位十六进制 SHA-256。此模式以该指纹作为服务器身份，仍检查证书有效期。换证时要同步更换各端指纹。邀请的 `TPR1.` 前缀后只有房间标识和入房口令。请单独向参与者提供中转配置，避免将可用的邀请公开发布。

在服务器上可通过 `openssl x509 -in /etc/twinplay-relay/fullchain.pem -outform DER | openssl dgst -sha256` 取叶证书指纹。两段 TLS 分别在中转服务终止，房间主机和客机都需信任该服务的运营者。

隔离进程也可设置 `TWINPLAY_RELAY_HOST`、`TWINPLAY_RELAY_PORT` 和 `TWINPLAY_RELAY_CERT_SHA256`。设置任意一项即使用环境变量，需在环境中提供主机名。否则优先使用程序旁的配置文件，两者都没有才使用标准包内置的中转。源码构建可在构建时从外部传入默认客户端配置。端口缺省为 `443`。文件存在但为空、格式不正确或无法读取时会提示配置错误。

客户端持续使用本次运行中首次校验通过的连接配置。连接失败可在原操作重试，客户端不会自动回退到公共中转。更换地址、端口、证书指纹或配置来源后请重启程序。各中转分别分配房间号，原房间需回到原中转恢复。

## 集成接口

`src/RelayTransport.cs` 由现有构建脚本自动编译。两个类型都位于 `TwinPlay` 命名空间。

- `RelayHostTransport.Open(Action<Stream> accept, Action<string> status)` 在工作线程调用，首次登记成功才返回。`Invitation` 此后固定。`accept` 在后台线程收到每位客机自己的双向连接，回调应尽快返回，可直接将连接转交工作线程。回调可并发触发。`status` 可为空，提供给连接状态提示，回调可由后台线程触发。
- `RelayHostTransport.OpenWithRoomCode(Action<Stream> accept, Action<string> status, Func<byte[]> describeDirect)` 在工作线程调用，成功返回时 `RoomCode` 可用，格式为 8 位 ASCII 数字字符串，保留前导零。同一对象重新登记沿用编号。`describeDirect` 在首次登记和自动重登时同步调用，最多 4096 字节，`null` 视为空描述。回调须线程安全并尽快返回，只提供公开的直连候选及房间验证标识。候选格式和校验由客户端负责。
- `RelayTransport.ResolveRoomCode(string code, bool useWan = false, CancellationToken stop = default)` 在工作线程仅查目录。输入可含复制产生的空白，格式不符抛 `RelayFailure.InvalidRoomCode`。返回 `RelayRoomInfo` 的 `Invitation` 和 `DirectDescriptor`。查号不占用成员名额，也不会触发房主 `accept`。客机查到房间后先调用 `RelayTransport.Connect(info.Invitation, stop)`，入房后再尝试直连。目录失联由中转错误处理，失联期间已建立的客户端直连不依赖目录。
- `RelayTransport.IsInvitation(string value)` 判断 `TPR1.` 前缀。`RelayTransport.Connect(string invitation, CancellationToken stop)` 在工作线程建立新的双向数据连接，握手失败抛出 `RelayTransportException`（`IOException` 的子类）。连接支持独立读写超时与一个读线程、一个写线程。房间握手完成后可按现有 `Network.ReadTimeout` 调整读超时。
- `RelayTransportException.Retryable` 区分临时网络故障、房间暂不可用、容量限制，以及已关闭房间、格式和身份等终止条件。客户端应限制客机重连总时长。服务收到房主正常关闭后会短期返回 `RelayFailure.Ended`，服务进程重启后则可能返回暂不可用。
- `Dispose` 关闭房主控制连接和管理的客机数据连接。短暂断线期间，控制连接会重试登记原邀请。若服务器进程重启，仍在运行的房主会重新登记原邀请，客机需要重新连接。客机成员身份由端到端房间握手校验。

### .31 目录协议

用同一个 TLS 端点和 `TPR1` 魔数，原 `REGISTER=1`、`JOIN=2`、`PAIR=3` 与控制帧保持兼容。下表字节数采用十进制。请求成功仍以 `OK=0` 起始，失败回复沿用 .30 状态码。

| 操作 | 魔数和操作字节后的请求字段 | 成功回复中 `OK` 后的字段 |
| --- | --- | --- |
| `REGISTER_CODE=4` | 房主随机口令 32 字节、客机口令 32 字节、预计房号 8 字节（首次登记用 8 个 NUL）、描述长度 2 字节（大端）、描述 | 房号 8 字节，随后继续原控制流 |
| `RESOLVE_CODE=5` | 房号 8 字节 | 房间 ID 32 字节、客机口令 32 字节、描述长度 2 字节（大端）、描述，随后关闭查询连接 |
| `REVOKE_CODE=6` | 房主随机口令 32 字节、客机口令 32 字节、房号 8 字节 | 空，随后关闭请求连接 |
| `REPORT_DIRECT_ROUTE=8` | 房间 ID 32 字节、客机口令 32 字节、成员 ID 16 字节、房主入房刻度 8 字节（小端双精度秒数）、线路 1 字节（同机 2、LAN 3、Radmin 4、WAN 6） | 空，随后关闭请求连接 |
| `REPORT_MEMBER_ROUTE=9` | 与操作 8 同格式。末字节也可为 `0x80`，表示该入房刻度对应的 ECS 线路完成两次试连后继续保留 | SQLite 提交后回复 `OK`，随后关闭请求连接 |

房主在控制连接上发送 `END` 后，服务会撤销号码及活跃中转房间。若关闭时控制连接已断开，客户端会在独立连接上尝试撤销。异常退出或目录不可达时，目录在检测到控制连接失联后停止提供查询。失联期间查号返回暂不可用，持有原凭据的房主可重登原号。查询已经返回的凭据仍由实际直连握手或中转入房验证。

### 查看成员线路

房间成员列表显示每位成员的最近确认线路。两轮试连均实际完成且客机继续走 ECS 时，列表会显示继续使用 ECS 的原因。连接中断取消的试连仅计入启动预算。失去已确认的直连并回到 ECS 时，新入房记录显示 ECS。运维可按服务的 SQLite 状态查询同一成员的线路历史。

```sh
sudo -u twinplay-relay /usr/bin/python3 -B /opt/twinplay-relay/current/server.py routes \
  --room-code-db /var/lib/twinplay-relay/room-codes.sqlite3
```

命令按房间、成员和 `host_tick` 数值升序输出 JSON，每行一条确认线路。可加 `--room` 和 `--member` 筛选匿名标识。每位成员刻度最大的记录标为 `latest: true`。`attempts: 2` 表示该 ECS 线路已确认完成两次试连并继续中转，`attempts: 0` 表示该行尚无这项报告。两次失败只更新原中转记录的说明。之后到达的旧刻度报告可补齐历史，较新线路仍保持当前状态。

房主用原邀请重登时房间标识保持一致。同一客机自动恢复时，成员标识保持一致。数据库仅保存既有脱敏算法生成的房间和成员标识、房主入房刻度、服务端接收的 UTC 时间、线路及试连结果。刻度来自同一房主的单调时钟，仅用于房间内排序。线路记录不含房号、邀请凭据、原始成员 ID、地址、昵称或片源。`journalctl -u twinplay-relay -o cat -g '^MEMBER_ROUTE '` 仍可查看线路写入时的日志；完整记录和最终试连说明以 SQLite 查询为准。

直连客机确认线路开始实际承载后，用首个心跳的房主刻度经独立 TLS 请求上报。服务验证现有房间的客机口令，按匿名房间、成员和刻度把同一事件提交一次。操作 9 的 `BUSY=2` 包括暂时无法提交，`UNAVAILABLE=1` 也可表示试连说明对应的中转行尚未写入。重投成功事件仍回复 `OK`。同键但线路不一致返回 `ROUTE_CONFLICT=5`（旧操作 8 返回 `INVALID=3`）。中转服务观察到受支持的房间协议（10 至 13）入房响应及匹配心跳应答后，使用该中转连接的首个心跳刻度写入同一张表；查号、未确认的配对和拒绝的入房不生成记录。

有目录数据库的新服务启动时补建线路表，无需改 unit。操作 8 仍可供旧客机上报直连，返回成功时记录也已落盘。旧服务不识别操作 9，新客机仍可通过操作 8 报告成功直连。旧服务日志回复只表示接收。新版客机在会话内后台重试持久上报，使用独立的重试周期。明确返回房间已结束或同键线路冲突时，该事件结束并记下原因。既有历史日志不会导入线路表。无目录数据库模式仍可使用原中转邀请及查看日志。

两类上报共用独立的 8 个短连接槽位，受每来源每分钟 60 条、全服务每分钟 600 条限制。每个房间最多保存 8192 条直连记录。服务观察到的 ECS 入房通过后台任务写入并在遇到暂时存储故障时退避重试。该观察队列属于运行中的进程，最多保留 512 条。存储长期不可写、待写队列溢出或服务进程在恢复前退出时，未提交观察仍可能缺失。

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

默认允许 64 个房间和 512 条普通房间连接，单房间同时最多 16 位客机。每位中转客机占用两条独立数据连接。读到请求头后，短线路上报使用另外 8 个连接槽位。完成 TLS 握手但尚未完成请求头分类的请求最多 64 条，整个请求沿用 5 秒握手期限。房主控制连接断开时，已接通的数据连接可继续工作，待接通的客机会收到断开。60 秒后释放该房间剩余连接。只要原房主进程仍在，控制连接恢复后即可重新登记相同邀请。服务重启会中断当前中转数据连接，客户端随后通过房主重新登记的邀请接回。

### 启用目录与回退

先在隔离 TLS 端点用 .30 客户端验证原邀请，再验证 .31 查号、正式中转和服务重启后的原号恢复。示例 systemd unit 启用 `StateDirectory=twinplay-relay`，以 `0700` 保护状态目录，并将 `--room-code-db` 指向该目录中的 `room-codes.sqlite3`。部署前保留当前 unit 和发布目录，确认 TCP 49443 无活动连接后更新 unit，运行 `daemon-reload` 并重启。目录使用 Python 标准库 SQLite，每个数据库由一个中转服务实例使用。

数据库保留已发号码、房间 ID、客机口令的哈希和撤销状态，受服务状态目录权限保护。候选描述和实际邀请凭据在内存中。旧号码不会重新分配给其他房间。单个目录数据库最多签发 100 万个号码，到达上限后已有房主仍可重登。查号每分钟限制单个 IPv4 或 IPv6 /64 来源 60 次、全服务 600 次。首次分配相应限制为每来源 16 次、全服务 120 次。超限返回忙，现有中转流不经过这些配额。

回退到 .30 时恢复旧 `ExecStart` 与旧代码，保留原数据库文件和目录。.30 的房主和客机可继续使用原邀请。回退期间，.31 的新开房与查号请求会收到协议拒绝，原 .31 房主会继续尝试恢复登记。恢复 .31 时复用同一个数据库，保留原有号码归属与撤销记录。切换版本时保留数据库及 SQLite 临时文件，避免拿旧数据库覆盖当前号码账本。

## 本机传输探针

在 Windows 上以临时目录运行 `tests/relay30/Run-TransportProbe.ps1 -OutputDirectory <临时目录>`。探针使用现有构建、Python 3.10+ 和 OpenSSL。可用 `-OpenSsl` 指定 OpenSSL 程序路径。探针启动独立的命令行进程，使用临时证书，并将结果写入 `transport-probe.txt`。检查内容包括证书拒绝、两房间与双客、双向 4,096 槽分集和 48 KiB JPEG、单客写阻塞、房主控制连接掉线、重新登记、待配对和结束房间的清理。

运行 `tests/relay31/Run-RoomCodeProbe.ps1 -OutputDirectory <临时目录>` 验证目录行为。该探针也接受 `-OpenSsl`，使用独立的房主、客机和服务命令行进程，以及临时证书与数据库。结果写入 `room-code-probe.txt`，覆盖查号隔离、活动房间和历史号码的碰撞、限流、房号恢复及撤销。传入 `-LegacyServer <.30 的 server.py 路径>` 可实际启动 .30 进程验回退与再升级。省略此参数时用目录关闭模式模拟协议回退。

线路探针也使用上述目录命令，通过本机 TLS 验证延迟直连报告的房主刻度、上报池满时的最后一个中转配对槽位、无效请求、重复上报、未完成入房、分片应答、日志写入故障和 SQLite 提交失败。存储恢复、重开数据库和重投后，探针核对运维查询的线路及试连说明。使用 `tests/preview30/Invoke-RelayAcceptance.ps1 -Case RoomCodeRoutes` 配合候选清单、合成视频、Python 和 OpenSSL，可在未切入的隔离桌面启动房主、两位客机和一位失败入房探针。测试核对同机与本地 TLS 中转的实际套接字、服务重启后同一成员切换为同机，以及按房主刻度排序的三条线路记录。用 `-Case RoomCodeRouteCompatibility -ExpectedVersion 0.1.0` 复跑房间行为，可传入既有客户端清单或用 `-DirectoryServer` 指定既有 `server.py`。
