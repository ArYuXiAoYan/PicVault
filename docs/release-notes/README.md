# 各版本更新日志（单版本文件）

每个文件都是该版本独立的 Markdown 发行说明，可直接复制到 GitHub Release 正文；汇总版见仓库根目录的 [`RELEASE_NOTES.md`](../../RELEASE_NOTES.md)，原始记录见 [`CHANGELOG.md`](../../CHANGELOG.md)。

GitHub 上每个已发布版本的 Release 正文与该版本的单版本文件一致（开头是一句「Windows 桌面版，解压后运行 PicVault.exe。」），附件为同名的 `PicVault-<版本>-win64.zip`。

## 归档约定

每次发版都把下面几件事做齐：

1. **`CHANGELOG.md`**：在最上方新增 `## <版本>` 段，记录本次的原始变更（改动点、原因、实测数据）。
2. **`docs/release-notes/v<版本>.md`**：新建该版本的单版本发行说明，格式固定：
   - `# PicVault v<版本> 更新日志`
   - `> 发布日期：YYYY-MM-DD　·　更新主题`
   - 正文（按 `### 新增 / 修复 / 优化` 等分组）
   - 分隔线 + `**下载**` 行：安装包链接、大小与字节数、[Release 页面]、SHA-256
3. **`docs/release-notes/README.md`**（本文件）：在下方「文件索引」表加一行，写上发布包大小与 SHA-256。
4. **`RELEASE_NOTES.md`**：在「版本一览」表加一行，并在对应位置插入与单版本文件一致的完整段落（含下载行与 SHA-256）。
5. **`README.md`**：更新版本相关的说明（特性表、下载文件名、目录结构等）。
6. **`build/build.ps1`、`publish-to-github.ps1`**：默认版本号改为新版本；重新打包 `release/PicVault-<版本>-win64.zip`。
7. **GitHub Release**：`publish-to-github.ps1 -CreateRelease` 会自动读取 `docs/release-notes/v<版本>.md` 作为 Release 正文并上传同名安装包；正文里应能看到该版本的更新内容，而不是只有一句占位说明。
8. **本地归档**：`release/` 目录保留全部历史版本的 zip，并生成 `SHA256SUMS.txt`（每行 `<sha256>  <文件名>`，可用 `certutil -hashfile <文件> SHA256` 或 `Get-FileHash` 对照）。`release/*.zip` 不入库，以 GitHub Release 附件为准；两者的 SHA-256 应完全一致。

未单独发布过的内部版本（如 v1.1.1）也保留单版本文件，但索引里注明「未单独发布」，没有安装包与校验值。

## 文件索引

| 版本 | 发布日期 | 单版本文件 | 安装包 | 大小 | SHA-256 |
| --- | --- | --- | --- | --- | --- |
| v1.3.4 | 2027-01-01 | [v1.3.4.md](v1.3.4.md) | ``PicVault-1.3.4-win64.zip`` | 21.7 MB（22,777,293 字节） | ``914fdbb9dbef08dbc2e1e02f54087f3ad4e494b3686463f11d4693eaa4bfd692`` |
| v1.3.3 | 2026-12-30 | [v1.3.3.md](v1.3.3.md) | `PicVault-1.3.3-win64.zip` | 21.7 MB（22,777,067 字节） | `bfc473d4691b73b17a8516e4778aee16df92d6912afc77540524a1be6a32eec5` |
| v1.3.2 | 2026-12-26 | [v1.3.2.md](v1.3.2.md) | `PicVault-1.3.2-win64.zip` | 21.1 MB（22,108,146 字节） | `ce67506cf6915f1c407adf47d8d86d6c5aa96fc716ee459d29f41ce21f675fe8` |
| v1.3.1 | 2026-12-24 | [v1.3.1.md](v1.3.1.md) | `PicVault-1.3.1-win64.zip` | 21.7 MB（22,714,213 字节） | `cf1ae0a06cdf815cb04b2069f780b66b80d6a9f6ac1831e557fa017146b4b99a` |
| v1.2.3 | 2026-12-24 | [v1.2.3.md](v1.2.3.md) | `PicVault-1.2.3-win64.zip` | 340 KB（348,253 字节） | `cf9292a167902225e41e20c28865469c685291db7cf48a7403e8ec2383fe83f5` |
| v1.3.0 | 2026-12-24 | [v1.3.0.md](v1.3.0.md) | `PicVault-1.3.0-win64.zip` | 21.7 MB（22,713,914 字节） | `2411909af750ae2366f3bc1a99d85a33fde12135d3acc422be97430f0c3392ef` |
| v1.2.2 | 2026-12-22 | [v1.2.2.md](v1.2.2.md) | `PicVault-1.2.2-win64.zip` | 340 KB（348,149 字节） | `fb6d9835383bb9271394cac6cfa9f524b87aab2c331f472e7c4f32a4d8b152f2` |
| v1.2.1 | 2026-12-20 | [v1.2.1.md](v1.2.1.md) | `PicVault-1.2.1-win64.zip` | 345 KB（353,391 字节） | `c55ac0b2eda267796b1f5be68c3212874b16d85e5dd1c18e94b4bc59cd6e3631` |
| v1.2.0 | 2026-12-20 | [v1.2.0.md](v1.2.0.md) | `PicVault-1.2.0-win64.zip` | 334 KB（342,404 字节） | `e99cf1185a029c3281f89b9309e18519c17b0e1f8a415e2e7ae5251b35ccc7ae` |
| v1.1.2 | 2026-12-18 | [v1.1.2.md](v1.1.2.md) | `PicVault-1.1.2-win64.zip` | 333 KB（340,791 字节） | `b31821cb7456940df36faa41c5e55068c7944950a00b7014ce4bbda9b1e10cc2` |
| v1.1.1 | 未单独发布 | [v1.1.1.md](v1.1.1.md) | — | — | — |
| v1.1.0 | 2026-12-14 | [v1.1.0.md](v1.1.0.md) | `PicVault-1.1.0-win64.zip` | 303 KB（310,475 字节） | `d0236c417c4f467b6aa131bbdde3abd0db54c33622c786b0d6c88a0fb96ed477` |
| v1.0.0 | 2026-12-12 | [v1.0.0.md](v1.0.0.md) | `PicVault-1.0.0-win64.zip` | 288 KB（294,750 字节） | `4f4249fe53c3e29250a32766c9b2c73668c325dc6c70b465d273b6c9b57d9701` |

安装包下载地址统一为 `https://github.com/ArYuXiAoYan/PicVault/releases/download/v<版本>/PicVault-<版本>-win64.zip`，Release 页面为 `https://github.com/ArYuXiAoYan/PicVault/releases/tag/v<版本>`。
