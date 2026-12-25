# HSQuant

我是一个高三学生，这个项目是我从高二开始想开发的，但是现在完成了这一版，之前做过很多，大多不符合预期。
我能力有限，我学习的是文科。语言学习和其他知识很欠缺。大部分使用AI来进行开发。
我在学校也是情绪非常不稳定，在学校也很压抑。
我不知道这个软件能给我带来什么，我现在正处在迷茫的状态。
希望可以有一些高素质人才帮助我开发软件，指出错误，把软件做的更好，让我向正确道路上前进。

软件的特色有哪些？
1.软件拥有教室端和学生端，贴合了学校的电子大屏和教师的电脑，数据互通，实时加减分查看学生的量化分数，学生也可以在教室的电子大屏上进行加减分。
2.座位表编辑器，教师可以在座位表编辑器中进行编辑教室的座位表，学生个人数据实时查看，有利于解决教师排学生座位时的困难。
3.学生端有转盘和抽卡功能，教师通过在教师端自己设置抽取的库，自定义学生端的抽奖库。
4.教师端的高定操作也考虑了很多的实际功能。

你也可以访问我的网站：[https://hensieye.space](https://hensieye.space) 下载正式版体验完整的软件


## 如何登录查看？

所有协作者使用同一组公开演示账号：

- 账号：`demo`
- 密码：`demo`

打开软件后，登录框会预填这组账号。登录成功即可查看和试用界面。

## 编译

需要 Windows 10/11 x64，以及 .NET 8 SDK


软件的实时使用界面：

<img width="1346" height="893" alt="product" src="https://github.com/user-attachments/assets/d0ec5f11-1413-4336-bed5-85cb81f233ed" />
<img width="684" height="459" alt="P1" src="https://github.com/user-attachments/assets/5265fa8d-8cf7-47fe-8abe-58d1b6172014" />
<img width="685" height="457" alt="P2" src="https://github.com/user-attachments/assets/1e5309e1-6247-4a5e-bea3-ccad40313670" />
<img width="382" height="312" alt="P3" src="https://github.com/user-attachments/assets/cc343ff1-5750-46d7-b0b2-c111ee740e00" />
<img width="442" height="340" alt="P4" src="https://github.com/user-attachments/assets/4b49329a-dc69-419a-9f68-e89e232f22f5" />
<img width="341" height="243" alt="P5" src="https://github.com/user-attachments/assets/d9bc6724-fec5-4661-9bb1-bf3f66e72df2" />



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

欢迎提交 Issue 和 Pull Request。

## 许可证

本仓库使用 [MIT License](LICENSE)。你可以自由使用、修改和再发布，但需保留版权声明。
