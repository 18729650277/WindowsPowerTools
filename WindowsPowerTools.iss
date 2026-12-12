; ------------------------------------------------------------------
; Windows Power Tools —— Inno Setup 安装脚本
;
; 编译：ISCC.exe WindowsPowerTools.iss
; 或由 build.ps1 自动调用（会先发布 dist\exe，再编译本脚本）。
;
; 说明：安装向导使用随包附带的简体中文语言文件 installer\ChineseSimplified.isl
; （Inno Setup 6.5.0+ 官方中文翻译；个别新增条目缺失时自动回退到英文 Default.isl）。
; ------------------------------------------------------------------

#define MyAppName "Windows Power Tools"
; 版本号格式 x.x.xxx，由 build.ps1 读取 csproj 后通过 /DMyAppVersion= 传入；
; 单独编译本脚本时使用下面的默认值。MyAppVersionNumeric 是给 VersionInfoVersion 用的四段纯数字。
#ifndef MyAppVersion
  #define MyAppVersion "1.1.000"
#endif
#ifndef MyAppVersionNumeric
  #define MyAppVersionNumeric "1.1.0.0"
#endif
#define MyAppPublisher "BytesThrong"
#define MyAppURL "https://space.bilibili.com/3546662041553153/"
#define MyAppExeName "WindowsPowerTools.exe"

; 代码签名证书与密码（由 build.ps1 通过 /D 传入；单独编译本脚本时使用下面的默认值）
#ifndef MyCertFile
  #define MyCertFile "C:\Users\Administrator\Desktop\Cert\BytesThrong Cert.pfx"
#endif
#ifndef MyCertPassword
  #define MyCertPassword "pwd"
#endif

[Setup]
; AppId 是应用的唯一标识，升级安装时不能改动（改动会被识别成另一个程序）
AppId={{7BA1B0ED-6C90-4A56-B68A-6013EEF898B0}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
AppCopyright=Copyright (C) 2026 {#MyAppPublisher}. All rights reserved.
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} 安装程序
VersionInfoProductName={#MyAppName}
VersionInfoVersion={#MyAppVersionNumeric}
DefaultDirName={autopf}\WindowsPowerTools
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#SourcePath}dist\installer
OutputBaseFilename=WindowsPowerTools-Setup-{#MyAppVersion}
SetupIconFile={#SourcePath}WindowsPowerTools\Assets\WindowsPowerTools.ico
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; 程序关闭由 [Code] 的 InitializeSetup 负责：打开安装包时结束已安装且正在运行的实例
CloseApplications=no
RestartApplications=no

[Languages]
; 以英文 Default.isl 为底稿，简体中文覆盖其中的条目
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl,{#SourcePath}installer\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; 免安装版的全部文件（自包含运行时）
Source: "{#SourcePath}dist\exe\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; 代码签名证书：安装时静默导入受信任存储，安装完成后从临时目录删除（不在系统里留下私钥文件）
Source: "{#MyCertFile}"; DestDir: "{tmp}"; DestName: "BytesThrongCert.pfx"; Flags: deleteafterinstall

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; 静默安装代码签名证书：受信任根 + 受信任发布者（静默安装时同样执行）
Filename: "certutil.exe"; Parameters: "-f -p ""{#MyCertPassword}"" -importpfx Root ""{tmp}\BytesThrongCert.pfx"""; Flags: runhidden waituntilterminated
Filename: "certutil.exe"; Parameters: "-f -p ""{#MyCertPassword}"" -importpfx TrustedPublisher ""{tmp}\BytesThrongCert.pfx"""; Flags: runhidden waituntilterminated
; 安装结束时以「当前（管理员）身份」启动，避免以原用户令牌启动导致错误 740（需要提升权限）
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent runascurrentuser

[UninstallDelete]
; 程序把配置写在 exe 同目录时，卸载时一并清掉，避免残留
Type: files; Name: "{app}\settings.cfg"

[Code]
// 开始安装前（此时 {app} 已初始化）：如果程序已安装且正在运行，先让它自行退出，避免文件被占用
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  AppExe: String;
begin
  Result := '';
  NeedsRestart := False;

  AppExe := ExpandConstant('{app}\{#MyAppExeName}');
  // 只有已安装（{app} 下存在主程序）时才处理，避免误关便携版
  if not FileExists(AppExe) then
    Exit;

  // 优先请求运行中的实例释放驱动、清理资源后自行退出
  Exec(AppExe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  // 兜底：旧版本不支持 --exit 时强制结束（进程不存在时返回 128，可忽略）
  Exec(ExpandConstant('{sys}\taskkill.exe'),
       '/F /T /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(800);  // 等待文件句柄释放
end;
