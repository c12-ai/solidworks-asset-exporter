# 真实装配包回放

从一个已有版本还原 `ExportCompletion`，调用当前插件的 `WanxiangExportUploader.Upload`。适合修改预检、上传顺序、版本规则或解析接口后做回归。无需 SOLIDWORKS。CAD 导出、插件窗口和 Windows 凭据存储仍需上游验证。

## 运行条件

- 在插件仓库根目录执行。使用 Bash 和带有 xbuild、mcs 的 Mono。若使用解压版 Mono，将 `MONO_ROOT` 设为包含 `bin` 和 `lib` 的目录。
- 同级目录放置 `wanxiang-mvp` 和 `wanxiang-data-service`，或设置 `WX_REPO`、`DATA_REPO` 指向各自仓库。两个仓库分别需要已安装开发及测试依赖的 `backend/.venv` 和 `.venv`。使用 Python 3.11 或更新版本。脚本使用万象的项目规则测试夹具，数据服务需已支持装配包版本保护。
- 快照包含设计源文件。请存放到仓库外有访问限制的本地目录，准备足够空间容纳快照、临时 ZIP 和隔离 NAS 副本。仅使用可信的内部样本。

## 只读获取一次

以下命令使用本机配置的只读来源，变量分别填写数据服务地址、装配 UUID 和数字版本。下载目录必须尚不存在。若已有完整本地快照可跳过本步。

```bash
WX_REPO=${WX_REPO:-../wanxiang-mvp}
sample="$(mktemp -d)/snapshot"
"$WX_REPO/backend/.venv/bin/python" tests/replay/fetch.py \
  "$DATA_URL" "$ASSEMBLY_UUID" "$VERSION" "$sample" \
  --key-file "$HOME/.config/wanxiang/data-service-api-key"
```

下载器只发 GET，按报告中的 created_assets 和 reused_assets 获取精确版本。仅下载报告和清单声明的文件，逐项校验大小和 SHA-256。快照包含一个 `assembly_package/{uuid}/vN` 和若干 `assets/{uuid}/vN`。请保留原始文件名及内容，避免把 CAD 文件、密钥或运行日志提交到 Git。

## 本地回放

```bash
tests/replay/run.sh "$sample" pass formal
```

第二个参数指定期待的业务结果，可选 `pass`、`reject`、`needs_review`。第三个参数独立选择万象测试项目规范，默认 `formal` 使用正式物理解析测试基线，`legacy` 使用历史规则。按项目和版本预先选定期望值。真实项目的本地槽位配置和已发布的规则快照可能不同。

| 模式 | 断言 |
|---|---|
| pass | 先少发 XML 实际引用的一个对象，检查缺少精确版本时仅有预检拒绝。补发后复用已注册对象，核对入库前后全部装配文件的路径和哈希、运行正式解析、验证事件。再次上传同版应收到版本冲突，文件保持不变，仅新增一条预检拒绝事件。 |
| reject 或 needs_review | 按原样发布全部对象，验证对应预检结果，检查没有装配目录或解析任务，仅产生对应预检事件。 |

脚本每次构建插件，在临时目录内启动两个回环 HTTP 服务，用独立 SQLite、数据目录和测试令牌执行。回放无需生产凭据。司南通过万象实际投递队列和本地接收函数核对项目、装配版本、事件顺序和状态，外部司南服务不会收到测试事件。脚本退出时清理运行目录，保留输入快照供复跑。若快照不再需要，请按本地数据保留要求清理。
