# HSQuant（开源演示版）

这是 HSQuant 的 **GitHub 开源协作版**，与日常运营使用的正式版分开存放。

正式版仍在原来的工程目录中，不会被这份源码改动。

## 这份源码做了哪些空化

- 去掉了线上服务器地址，软件不再连接正式环境
- 去掉了日志上报密钥
- 登录、班级表、设置、记录都改为本机处理
- 云端 AI、扫码登录、在线更新在本版本中关闭
- 本机数据目录使用 `HensieyeQuantOpen`，不会和正式版互相覆盖

## 登录查看

所有协作者使用同一组公开演示账号：

- 账号：`demo`
- 密码：`demo`

打开软件后，登录框会预填这组账号。登录成功即可查看和试用界面。

## 编译

需要 Windows 10/11 x64，以及 .NET 8 SDK。

```bat
dev.cmd
```

或：

```bat
dotnet build -c Release
```

编译产物在：

`bin\Release\net8.0-windows10.0.19041.0\win-x64\HensieyeQuant.exe`

## 协作说明

欢迎提交 Issue 和 Pull Request。请不要把正式服务器、真实账号、密钥或学生数据写回这份开源源码。

## 许可证

本仓库使用 [MIT License](LICENSE)。你可以自由使用、修改和再发布，但需保留版权声明。
