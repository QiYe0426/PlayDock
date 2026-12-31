# GitHub 登录与公开查询

游客能搜索、安装和启动游戏。Windows 发行包已内嵌 PlayDock 的公开 OAuth Client ID，直接使用 [GitHub Device Flow](https://docs.github.com/en/apps/oauth-apps/building-oauth-apps/authorizing-oauth-apps#device-flow)。点击登录，浏览器会打开 GitHub 官方验证页面，输入界面显示的短码并确认即可。旧版已有公开资料的用户可在「设置 → GitHub 账号」里重新授权。

## 默认设备授权

应用不申请额外 scope。收到额外授权范围时拒绝登录。确认身份后，凭证只用于 GitHub 官方 API 的公开仓库搜索及版本信息请求。不会发送给游戏网站、图片、安装包或下载重定向地址。登录后仍受 GitHub 限流。凭证失效时回退到游客额度。

公开资料写入 `%LOCALAPPDATA%\PlayDock\profile.json`。访问令牌由 Windows DPAPI 按当前用户加密并绑定账号和应用，保存至同目录下的 `github.dat`。退出会删除本机凭证和资料。若要撤销 GitHub 端的授权，进入 [应用授权设置](https://github.com/settings/applications)。

构建使用 `auth/client-id.txt` 的公开 Client ID。自行分发时可为自己的 OAuth App 开启 Device Flow 并替换该文件。修改应用显示名可直接编辑原 GitHub 应用。请勿打包 Client Secret、用户令牌或个人资料。

## 可选的浏览器登录服务

另有仅验证身份的浏览器授权码服务，不给客户端下发令牌，查询仍走游客额度。若配置服务地址则优先使用该服务。

1. 在 GitHub 的 [OAuth Apps 设置](https://github.com/settings/developers) 中注册一个专用于 PlayDock 登录的 OAuth App。填写产品主页，回调地址填 `http://127.0.0.1/callback`。应用运行时会监听临时端口，GitHub [支持这种回调](https://docs.github.com/en/apps/oauth-apps/building-oauth-apps/authorizing-oauth-apps#loopback-redirect-urls)。不需要启用设备码。
2. 在身份验证服务器上使用 Node.js 22 或更高版本。通过服务器的密钥管理配置 `PLAYDOCK_GITHUB_CLIENT_SECRET`，另设 `PLAYDOCK_GITHUB_CLIENT_ID`。不要把密钥放到桌面端、版本库或发行包。运行 `node auth/server.mjs`，无需安装依赖。
3. 让 HTTPS 反向代理把 `POST /start` 和 `POST /complete` 转给同一台服务器的 `127.0.0.1:8787`。可通过环境变量 `PORT` 调整端口。代理应限制请求频率和大小，禁止记录请求体和响应体。若使用路径前缀，请在转发前去掉前缀。登录请求仅在单个进程内存中保留五分钟。
4. 在 `PlayDock.exe` 旁边创建 UTF-8 格式的 `identity.json`。示例中两项都要替换。服务地址填写上述 HTTPS 基址，末尾不用加 `/start`。

```json
{
  "clientId": "YOUR_PUBLIC_CLIENT_ID",
  "serviceUrl": "https://login.example.org"
}
```

也可在启动桌面程序前设置 `PLAYDOCK_GITHUB_CLIENT_ID` 和 `PLAYDOCK_IDENTITY_URL`，它们优先于配置文件。若需要分发，确保这两项公开配置随程序一起提供。重新启动后点击「GitHub 登录」，确认浏览器中的应用名称和账号。

## 验证可选服务

在项目根目录运行 `node --test auth/server.test.mjs` 可以隔离验证服务的授权状态、PKCE、权限检查和资料筛选，无需真实 GitHub 账号。

客户端只在本机回环地址接收授权码。服务验证一次性的 state 和 PKCE 后向 GitHub 换码，拒绝授权范围不为空的令牌，再用 [GET /user](https://docs.github.com/en/rest/users/users#get-the-authenticated-user) 确认身份。服务不保存令牌，不向客户端下发令牌。若原先给应用授过额外权限，请在 [GitHub 应用授权设置](https://github.com/settings/applications) 撤销旧授权再登录。

资料文件只用于显示，不可作为访问其他服务或执行受保护操作的身份凭据。
