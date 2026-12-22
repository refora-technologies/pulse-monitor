; Pulse Monitor — Inno Setup Installer Script
; Package: com.reforatech.pulse
; © 2025-2026 Refora Technologies

[Setup]
AppId={{B8F3E2A4-9D1C-4F7E-A5B2-3C8D6E9F1A2B}
AppName=Pulse
AppVersion=1.4.0
AppVerName=Pulse v1.4.0
AppPublisher=Refora Technologies
AppPublisherURL=https://reforatech.com
AppSupportURL=https://reforatech.com
AppContact=reforatech@gmail.com
DefaultDirName={autopf}\Refora\Pulse
DefaultGroupName=Refora Technologies
OutputDir=installer
OutputBaseFilename=PulseSetup
SetupIconFile=Resources\Icons\pulse.ico
UninstallDisplayIcon={app}\Pulse.exe
LicenseFile=LICENSE
InfoBeforeFile=THIRD-PARTY-NOTICES.txt
Compression=lzma2/ultra64
SolidCompression=yes
PrivilegesRequired=admin
DisableProgramGroupPage=yes

; Shown. Modern Inno Setup hides the Welcome page by default, which skipped straight to the
; licence: the first thing anyone saw of Pulse was the GPL, with no word of what it is.
DisableWelcomePage=no
UninstallDisplayName=Pulse

; Dark, because Pulse is. Its panel, its overlay and its website are all near-black and violet,
; and a white installer was the one place a user met something that did not look like Pulse.
; Forced rather than following Windows: this is the first impression of a dark product.
WizardStyle=modern dark

; Drawn by Resources\Installer\make-images.py from the logo and the website's type, at every
; size Inno Setup documents for the modern wizard. Setup picks the one that fits the screen,
; so nothing is stretched or blurred on a high-DPI display.
WizardImageFile=Resources\Installer\wizard-202x386.png,Resources\Installer\wizard-269x515.png,Resources\Installer\wizard-336x643.png,Resources\Installer\wizard-430x824.png,Resources\Installer\wizard-534x1022.png
WizardSmallImageFile=Resources\Installer\small-58.png,Resources\Installer\small-77.png,Resources\Installer\small-97.png,Resources\Installer\small-124.png,Resources\Installer\small-159.png

; What Windows shows for PulseSetup.exe under Properties > Details, and in the elevation
; prompt. Without these it described itself as an anonymous setup program.
VersionInfoVersion=1.4.0
VersionInfoProductVersion=1.4.0
VersionInfoProductName=Pulse
VersionInfoCompany=Refora Technologies
VersionInfoDescription=Pulse Setup
VersionInfoCopyright=Copyright (C) 2025-2026 Refora Technologies
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no

; Restart Manager only needs to care about Pulse itself. By default it inspects every exe
; and dll being replaced, which drags in the bundled PresentMon binary — and when it cannot
; get a clean answer about that file it stops with "unable to automatically close all
; applications" even though nothing of ours is running. The capture process is tied to
; Pulse's lifetime and killed outright before install, so Restart Manager has nothing useful
; to add there.
CloseApplicationsFilter=Pulse.exe

; Everything shipped here is x64 (Pulse, PresentMon, the PawnIO driver), so refuse to run
; anywhere it cannot work rather than installing and failing later.
;
; x64os, not x64compatible. They differ on exactly one machine: ARM64 Windows, which counts as
; x64-compatible because it can emulate x64 programs. Pulse itself would indeed run there, and
; PawnIO would not: it is a kernel driver, and a kernel does not emulate anything. The install
; would finish, the driver would fail, and every tile would read "--" with no explanation. Inno
; says the same thing in its own documentation, that driver installers want the OS identifiers.
ArchitecturesAllowed=x64os
MinVersion=10.0

; DisableDirPage defaults to "auto", which hides the folder page on an upgrade but shows it
; on a fresh install. Uninstalling clears the registry entry, so a later reinstall would
; offer the page again, and a different folder would leave the old install orphaned on disk
; with a working exe in it.
DisableDirPage=yes
UsePreviousAppDir=yes

; Deliberately no AppMutex. It is checked before the wizard even starts and can only refuse
; to continue, with a dead end telling people to go and close Pulse themselves. Setup closes a
; running Pulse itself instead, in PrepareToInstall, before Restart Manager looks.

; Acknowledged deliberately. The [UninstallDelete] entry below touches a per-user temp path,
; which in an elevated uninstall resolves to whichever account approved the UAC prompt. For
; the usual case — the signed-in user elevating themselves — that is the right folder, and
; when it is not, the entry simply matches nothing. Pulse also clears these on launch, but
; that stops happening once it is uninstalled, which is precisely when the cleanup matters.
UsedUserAreasWarning=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel2=This will install [name/ver] on your computer.%n%nPulse shows your temperatures, usage, power and frame rate in a small overlay you can keep on screen while you play. It is free and open source.%n%nIt is recommended that you close other applications before continuing.

[Tasks]
; Ticked by default, because most people install Pulse for temperatures and those need it. A
; choice, because FACEIT's anti-cheat will not start while it is installed, and Pulse works
; without it: those tiles explain themselves and offer the install later. Unticked for them
; when FACEIT is found; see CurPageChanged.
Name: "sensordriver"; Description: "Install the sensor driver (PawnIO) for CPU temperature, power and clock"; GroupDescription: "Sensor driver:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}";
Name: "startupentry"; Description: "Start Pulse when Windows starts"; GroupDescription: "System Integration:";

[Files]
Source: "publish\Pulse.exe"; DestDir: "{app}"; Flags: ignoreversion
; The native libraries Pulse loads, beside it rather than unpacked to %TEMP% at every launch,
; where something kept deleting them and the overlay or shortcuts failed to start. Every .dll
; the publish produced, so one added by a future dependency cannot be forgotten here.
Source: "publish\*.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
; The font is embedded in Pulse.exe, so its licence has to travel with the install.
Source: "Resources\Fonts\OFL.txt"; DestDir: "{app}"; Flags: ignoreversion
; Kept in {app} rather than {tmp}: the uninstaller needs it to offer driver removal, and a
; deleteafterinstall copy in {tmp} is long gone by then.
Source: "PawnIO_setup.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "Resources\PresentMon\PresentMon-2.5.1-x64.exe"; DestDir: "{app}\Resources\PresentMon"; Flags: ignoreversion
; The in-game overlay, with the two weights of the font it draws with and their licence. Only ever
; loaded into a game when the player turns the in-game overlay on.
Source: "publish\ingame\*"; DestDir: "{app}\ingame"; Flags: ignoreversion recursesubdirs createallsubdirs

; Only for setup itself, in its temporary folder: the window an update shows (MakeUpdateWindow).
Source: "Resources\Installer\update-*.png"; Flags: dontcopy
Source: "Resources\Fonts\PlusJakartaSans-Bold.ttf"; Flags: dontcopy
Source: "Resources\Fonts\PlusJakartaSans-Medium.ttf"; Flags: dontcopy

[Icons]
Name: "{group}\Pulse"; Filename: "{app}\Pulse.exe"; IconFilename: "{app}\Pulse.exe"
Name: "{group}\Uninstall Pulse"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Pulse"; Filename: "{app}\Pulse.exe"; IconFilename: "{app}\Pulse.exe"; Tasks: desktopicon; Check: DesktopIconWanted

[Run]
; The sensor driver and the startup task are not here any more. [Run] ignores what a program
; exits with: it reports only a failure to start one at all, so a driver installer that ran and
; refused looked exactly like one that worked, and setup finished saying everything was fine
; while every reading in Pulse would show "--". Both are run from [Code] instead, where the
; exit code can be looked at and said out loud. See InstallStep below.
Filename: "{app}\Pulse.exe"; Description: "Launch Pulse"; Flags: nowait postinstall skipifsilent runascurrentuser; Check: NotUpdating

[UninstallRun]
; Only remove the startup task if it actually points at *this* install. Every version shares
; the one task name, so deleting it unconditionally meant uninstalling an old copy silently
; broke "start with Windows" for the copy the user kept.
; The full path, not the name. The uninstaller runs elevated, and a bare name is looked up
; through a search path it does not control. Same reasoning as StartupTask.SchTasks.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""PulseMonitor"" /F"; Flags: runhidden; RunOnceId: "DelPulseTask"; Check: TaskTargetsThisInstall

[UninstallDelete]
; Includes copies set aside by an update while a game still had them loaded; see MoveAsideInGame.
Type: filesandordirs; Name: "{app}\ingame"

; Pulse is a single-file app, so .NET unpacks its native libraries here, into a differently
; named folder for every build. Left behind they accumulate and look like stray installs.
Type: filesandordirs; Name: "{localappdata}\Temp\.net\Pulse"

; Update downloads are deliberately locked down to Administrators and SYSTEM, so nothing
; running as the ordinary user can ever clear them out. Pulse tidies them on launch, but
; once it is uninstalled that stops happening — the uninstaller is the last chance, and it
; is elevated, so it is the only thing that can.
Type: filesandordirs; Name: "{localappdata}\Temp\Pulse-update-*"

; The logs, which nothing has ever removed.
;
; They live under %APPDATA% so that an upgrade cannot lose the history of a problem being
; reported, which is right. They are cleared on the way out, or uninstalling and
; reinstalling would leave a log of versions that are no longer installed, and a
; diagnostics file describing a Pulse that no longer exists.
;
; settings.json is deliberately left alone. That is the tile layout, the position, the
; shortcuts: work the user did, which they expect to find waiting if they install again.
; A log is our evidence, not their property, and it goes when we do.
Type: filesandordirs; Name: "{userappdata}\Refora\Pulse\logs"
; Which programs used the network and where: nobody expects that to stay behind.
Type: filesandordirs; Name: "{userappdata}\Refora\Pulse\network"

[Code]
var
  { Pulse itself started this, to update itself. }
  Updating: Boolean;

  { Set once every file is in place; an update that ends without it did not finish. }
  FilesInstalled: Boolean;

  { The page last passed over; see PassOverPage. }
  PassedOver: Integer;

  { The filled part of the update window's bar, and its full width. }
  BarFill: TBitmapImage;
  BarWidth: Integer;

const
  { Where Windows lists this installation; the AppId above with Inno Setup's ending. }
  InstalledAppKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{B8F3E2A4-9D1C-4F7E-A5B2-3C8D6E9F1A2B}_is1';

{ ── Updates started from inside Pulse ─────────────────────────────────────────────────────

  Someone who clicks Update Now has Pulse already: they accepted the licence and made their
  choices when they installed it. So an update asks nothing. It shows its progress, and opens
  Pulse again at the end. Installing Pulse for the first time, or by running the installer
  yourself, is the full wizard as always. }
function IsPulseUpdating(): Boolean;
begin
  Result := Updating;
end;

function NotUpdating(): Boolean;
begin
  Result := not Updating;
end;

{ Where Pulse is installed now, or '' when it is not. The app folder constant is not known yet
  when setup starts, nor when it ends early. }
function InstalledPulse(): String;
var
  Folder: String;
begin
  Result := '';
  if RegQueryStringValue(HKEY_LOCAL_MACHINE_64, InstalledAppKey, 'InstallLocation', Folder) then
    if FileExists(AddBackslash(Folder) + 'Pulse.exe') then
      Result := AddBackslash(Folder) + 'Pulse.exe';
end;

{ Pulse says so with a switch from 1.3.8 on, together with /SILENT. Versions before that start
  the installer with nothing, and are told by the folder they download it to. For those the
  wizard is there but passes over its own pages, below: setup cannot start itself again with
  the switches, because it keeps its own file locked while it runs. }
function InitializeSetup(): Boolean;
begin
  Updating := (InstalledPulse() <> '') and
              ((ExpandConstant('{param:pulseupdate|0}') = '1') or
               (Pos('\PULSE-UPDATE-', Uppercase(ExpandConstant('{srcexe}'))) > 0));
  Result := True;
end;

{ No licence, notices, folder or options: all of that was settled when Pulse was installed. }
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := Updating;
end;

{ The first page and the last cannot be skipped, so Next and Finish are pressed for them, once
  each. Put in the queue rather than pressed at once: this is called from inside the press that
  led here, and a press within a press is not finished properly. One press too many is worse than
  one too few: it lands on the step that follows, and installed everything twice. }
function PostMessage(Window: HWND; Message: LongWord; W, L: Longint): Boolean;
  external 'PostMessageW@user32.dll stdcall';

procedure PassOverPage(CurPageID: Integer);
begin
  if not Updating or WizardSilent() or (CurPageID = PassedOver) then
    exit;
  if (CurPageID = wpWelcome) or (CurPageID = wpFinished) then
  begin
    PassedOver := CurPageID;
    PostMessage(WizardForm.Handle, $0111, 0, WizardForm.NextButton.Handle);   { WM_COMMAND: clicked }
  end;
end;

{ ── The window an update shows ────────────────────────────────────────────────────────────

  Small, in Pulse's own colours and letters, with nothing to press: the logo, what is going on
  and how far it is. It covers the whole wizard, which goes on underneath as always, so every
  step and every error is still Inno Setup's. The pictures are drawn by
  Resources\Installer\make-images.py, whose measures the numbers here are. }
function AddFontResource(FileName: String; Flags: LongWord; Reserved: Longint): Integer;
  external 'AddFontResourceExW@gdi32.dll stdcall';
function SetWindowLook(Window: HWND; What: Integer; var Value: Integer; Size: Integer): Integer;
  external 'DwmSetWindowAttribute@dwmapi.dll stdcall delayload';

procedure ShowDone(Percent: Integer);
begin
  if BarFill = nil then
    exit;
  if Percent > 100 then
    Percent := 100;
  BarFill.Width := (BarWidth * Percent) div 100;
  BarFill.Visible := Percent > 0;
  WizardForm.Update;
end;

{ One of the pictures, at the scaling nearest above the screen's. }
function UpdatePicture(const Name: String): String;
var
  Percent: Integer;
begin
  Percent := (ScaleX(400) * 100) div 400;
  if Percent <= 100 then
    Percent := 100
  else if Percent <= 125 then
    Percent := 125
  else if Percent <= 150 then
    Percent := 150
  else
    Percent := 200;
  Result := Name + '-' + IntToStr(Percent) + '.png';
  ExtractTemporaryFile(Result);
  Result := ExpandConstant('{tmp}\') + Result;
end;

procedure AddLine(Cover: TPanel; const Text, FontName: String; Size, Colour, Top, Height: Integer);
var
  Line: TLabel;
begin
  Line := TLabel.Create(WizardForm);
  Line.Parent := Cover;
  Line.StyleElements := [];
  Line.AutoSize := False;
  Line.Alignment := taCenter;
  Line.SetBounds(ScaleX(16), ScaleY(Top), ScaleX(368), ScaleY(Height));
  Line.Color := $180A0C;
  Line.Font.Name := FontName;
  Line.Font.Size := Size;
  Line.Font.Color := Colour;
  Line.Caption := Text;
end;

procedure MakeUpdateWindow();
var
  Cover: TPanel;
  Back: TBitmapImage;
  Round: Integer;
begin
  ExtractTemporaryFile('PlusJakartaSans-Bold.ttf');
  ExtractTemporaryFile('PlusJakartaSans-Medium.ttf');
  AddFontResource(ExpandConstant('{tmp}\PlusJakartaSans-Bold.ttf'), $10, 0);
  AddFontResource(ExpandConstant('{tmp}\PlusJakartaSans-Medium.ttf'), $10, 0);

  WizardForm.Caption := 'Pulse';
  WizardForm.BorderStyle := bsNone;
  WizardForm.ClientWidth := ScaleX(400);
  WizardForm.ClientHeight := ScaleY(240);
  WizardForm.Position := poScreenCenter;

  Cover := TPanel.Create(WizardForm);
  Cover.Parent := WizardForm;
  Cover.BevelOuter := bvNone;
  Cover.SetBounds(0, 0, WizardForm.ClientWidth, WizardForm.ClientHeight);
  Cover.BringToFront;

  Back := TBitmapImage.Create(WizardForm);
  Back.Parent := Cover;
  Back.Stretch := True;
  Back.SetBounds(0, 0, Cover.Width, Cover.Height);
  Back.PngImage.LoadFromFile(UpdatePicture('update'));

  { In the language Pulse is in, which says it when it starts the update. }
  AddLine(Cover, ExpandConstant('{param:pulsetitle|Updating Pulse}'), 'Plus Jakarta Sans', 13, $FCF2F4, 124, 32);
  AddLine(Cover, ExpandConstant('{param:pulsenote|It opens again by itself when this is done}'), 'Plus Jakarta Sans Medium', 9, $CEA4A9, 158, 28);

  BarWidth := ScaleX(304);
  BarFill := TBitmapImage.Create(WizardForm);
  BarFill.Parent := Cover;
  BarFill.SetBounds(ScaleX(48), ScaleY(196), 0, ScaleY(6));
  BarFill.PngImage.LoadFromFile(UpdatePicture('update-bar'));
  BarFill.Visible := False;

  { Rounded corners where Windows draws them, from Windows 11 on; elsewhere this does nothing. }
  Round := 2;
  try
    SetWindowLook(WizardForm.Handle, 33, Round, 4);
  except
  end;
end;

procedure InitializeWizard();
begin
  if Updating then
    MakeUpdateWindow();
end;

{ The bar: closing Pulse is its first tenth, the files most of it, the driver the rest. }
procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
begin
  if MaxProgress > 0 then
    ShowDone(10 + Round((CurProgress * 80.0) / MaxProgress));
end;

{ An update that did not finish must not leave someone with no Pulse on screen. The Pulse that
  is there opens again, told why, and says so itself: a message from here would be closed by
  Windows at once, as setup is already ending. }
procedure DeinitializeSetup();
var
  Pulse: String;
  Code: Integer;
begin
  if not Updating or FilesInstalled then
    exit;
  Pulse := InstalledPulse();
  if Pulse <> '' then
    Exec(Pulse, '--update-failed', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

{ An update puts back no desktop icon that has been deleted since Pulse was installed. }
function DesktopIconWanted(): Boolean;
begin
  Result := not IsPulseUpdating() or FileExists(ExpandConstant('{autodesktop}\Pulse.lnk'));
end;

{ True when the PulseMonitor scheduled task runs an exe from the folder being uninstalled.

  /V /FO LIST is used rather than /XML on purpose: /XML emits UTF-16, which does not survive
  LoadStringFromFile, whereas the list format comes back in the console encoding. }
function TaskTargetsThisInstall(): Boolean;
var
  TempFile, AppPath: String;
  Content: AnsiString;
  ResultCode: Integer;
begin
  Result  := False;

  { The whole program, not the folder it sits in.

    This used to look for the folder name anywhere in the listing, which says yes to more than
    it means. An install at C:\Program Files\Pulse would match a task running
    C:\Program Files\Pulse-old\Pulse.exe, because the second contains the first, so uninstalling
    one copy could delete the startup task belonging to another. Matching the full path to the
    executable removes the family of near misses in one go. }
  AppPath := Uppercase(ExpandConstant('{app}\Pulse.exe'));
  TempFile := ExpandConstant('{tmp}\pulse_task_query.txt');

  { The whole line is wrapped in one more pair of quotes because cmd strips the outer pair
    when the command itself starts with a quoted path. }
  if Exec(ExpandConstant('{cmd}'),
          '/C ""' + ExpandConstant('{sys}\schtasks.exe') + '" /Query /TN "PulseMonitor" /V /FO LIST > "' + TempFile + '" 2>&1"',
          '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    if (ResultCode = 0) and LoadStringFromFile(TempFile, Content) then
      Result := Pos(AppPath, Uppercase(String(Content))) > 0;
  end;

  DeleteFile(TempFile);
end;

{ Builds a taskkill filter for one image name, owned by the account running this installer.

  The account name has to be substituted here rather than written as %USERNAME%. Exec calls
  CreateProcess directly, with no shell involved, and ExpandConstant is only applied to the
  program path above, not to the parameters. A literal %USERNAME% therefore reached taskkill
  unexpanded and matched no process at all, so every one of these kills silently did nothing.
  That is how the change which added this filter, to stop cleanup reaching other users, ended
  up stopping it reaching anyone.

  Falls back to matching on the image name alone if the account cannot be read, since killing
  slightly too much is better than the uninstaller failing to release its own files. }
function OwnProcessFilter(const ImageName: String): String;
var
  User: String;
begin
  Result := '/FI "IMAGENAME eq ' + ImageName + '"';

  User := GetEnv('USERNAME');
  if User <> '' then
    Result := Result + ' /FI "USERNAME eq ' + User + '"';
end;

{ Kills a frame capture process left behind by an older Pulse.

  From 1.1.0 the capture is tied to Pulse's lifetime and cannot outlive it, but a version
  being upgraded or removed may predate that. Its capture process holds
  Resources\PresentMon\PresentMon-2.5.1-x64.exe open, which is what made installs stall on a
  "the file is in use, try again" prompt and left the Resources folder behind afterwards. }
procedure CloseOrphanedCapture();
var
  ResultCode: Integer;
begin
  { Scoped to this user's own processes rather than by image name alone, which would end any
    similarly named process anywhere on the machine, including another user's. }
  Exec(ExpandConstant('{sys}\taskkill.exe'),
       '/F ' + OwnProcessFilter('PresentMon-2.5.1-x64.exe'),
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
end;

{ Closes a running Pulse before anything is removed.

  CloseApplications handles this during installation through the Restart Manager, but not
  during uninstallation — so uninstalling while Pulse was running left its files locked
  ("some elements could not be removed") and, worse, left the sensor driver in use, which
  made removing PawnIO fail silently even when the user had asked for it.

  Politely first, so Pulse can finish writing settings and release the driver handle;
  forcefully only if it is still there. Settings are written as they change, so nothing is
  lost either way. }
procedure CloseRunningPulse();
var
  ResultCode: Integer;
begin
  { Politely first. Note this only asks: Pulse minimises to the tray when its window is
    closed, so the request is expected to be declined and the forced kill below is what
    actually ends it. It is still worth sending, because a Pulse that does decide to exit
    here closes its sensor library cleanly and releases the driver handle, which is what
    lets PawnIO be removed afterwards. }
  Exec(ExpandConstant('{sys}\taskkill.exe'),
       OwnProcessFilter('Pulse.exe'),
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1500);

  { The sensor host is a second process running the same executable, so one image name
    covers both. It is also tied to Pulse's lifetime by a job object and would go on its
    own, but not before the uninstaller has already tried to delete the file it is running. }
  Exec(ExpandConstant('{sys}\taskkill.exe'),
       '/F ' + OwnProcessFilter('Pulse.exe'),
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(800);

  CloseOrphanedCapture();
end;

{ A game that is still running keeps the in-game overlay loaded until it closes, and Windows
  will not let a loaded library be overwritten, so an update would stop on it. It does allow one
  to be renamed: the running game keeps the old copy, set aside under another name, and every
  game started after the update loads the new one. Copies set aside earlier are removed once
  nothing has them loaded any more; one still in use just stays until next time. }
procedure MoveAsideInGame();
var
  Dir, Dll: String;
  Found: TFindRec;
begin
  Dir := ExpandConstant('{app}\ingame');
  if not DirExists(Dir) then
    exit;

  if FindFirst(Dir + '\pulse_ingame.*.old', Found) then
  begin
    try
      repeat
        DeleteFile(Dir + '\' + Found.Name);
      until not FindNext(Found);
    finally
      FindClose(Found);
    end;
  end;

  Dll := Dir + '\pulse_ingame.dll';
  if FileExists(Dll) and not DeleteFile(Dll) then
    RenameFile(Dll, Dir + '\pulse_ingame.' + GetDateTimeString('yyyymmddhhnnss', #0, #0) + '.old');
end;

{ Runs after the wizard, before Restart Manager looks for programs using our files and before
  any file is written, which is the only point where clearing the orphan actually helps. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Waited: Integer;
begin
  { The Pulse that started this update is closing itself, which takes a moment: it saves its
    settings and lets go of the sensor driver. Given ten seconds, then closed. }
  if IsPulseUpdating() then
  begin
    Waited := 0;
    while CheckForMutexes('Global\PulseMonitor_SingleInstance') and (Waited < 20) do
    begin
      Sleep(500);
      Waited := Waited + 1;
      ShowDone(1 + Waited div 4);
    end;
    ShowDone(6);
    CloseRunningPulse();
    ShowDone(10);
  end
  { Installed by hand over a running Pulse. Restart Manager cannot close it: the sensor host is a
    second Pulse.exe with no window to ask, so Restart Manager gives up on the whole list and
    setup stops with "unable to automatically close all applications". This runs before
    Restart Manager looks, so it finds nothing of ours running. }
  else if CheckForMutexes('Global\PulseMonitor_SingleInstance') then
    CloseRunningPulse();

  CloseOrphanedCapture();
  MoveAsideInGame();
  Result := '';
end;

{ Burn bootstrappers report 3010 when the removal succeeded but wants a reboot. }
function SucceededOrNeedsReboot(Code: Integer): Boolean;
begin
  Result := (Code = 0) or (Code = 3010);
end;

var
  DriverFailed:  Boolean;
  StartupFailed: Boolean;
  RebootWanted:  Boolean;

  { Whether the driver was already here before this install, so Pulse only takes credit for,
    and later offers to remove, a driver it put there itself. }
  DriverWasThere: Boolean;

  DriverNote: TNewStaticText;
  DriverChoiceMade: Boolean;
  UntickedForFaceit: Boolean;

const
  { Where Pulse records that it installed the driver. Read by the uninstaller. }
  PulseKey = 'SOFTWARE\Refora\Pulse';
  InstalledDriverValue = 'InstalledSensorDriver';

{ Whether FACEIT's anti-cheat is on this PC. FACEITService is the name FACEIT's own support
  pages give; the install folder covers a client whose service was removed. The same test
  Pulse uses in Services\SensorDriver.cs. }
function FaceitInstalled(): Boolean;
begin
  Result := RegKeyExists(HKEY_LOCAL_MACHINE_64, 'SYSTEM\CurrentControlSet\Services\FACEITService')
         or DirExists(ExpandConstant('{commonpf64}\FACEIT AC'));
end;

{ Runs one installation step and returns what it exited with, or -1 if it never ran.

  The Run section cannot do this. It checks whether a program could be started and then discards
  the exit code entirely, so a driver installer that started and refused was indistinguishable
  from one that succeeded. That is the worst thing to be quiet about here: without the driver
  there are no temperatures and no power readings, which is what most people install Pulse for,
  and the first they would know of it is every tile reading "--". }
function InstallStep(const Exe, Params, Message: String): Integer;
var
  Code: Integer;
begin
  { Guarded, because this now runs on the silent path too and a wizard nobody is shown is one
    more thing that can be absent. A missing caption is not worth failing an install over. }
  if WizardForm <> nil then
    WizardForm.StatusLabel.Caption := Message;

  if Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Result := Code
  else
    Result := -1;
end;

{ Whether the sensor driver is actually on this machine.

  This is the question that matters, and it is not the same question as what its installer
  returned. PawnIO's setup reports success in its own words and still exits non-zero, so
  checking the exit code told a machine with a perfectly working driver that its driver had
  failed. That is worse than not checking at all: the whole point of looking was to stop
  setup being quiet about a real failure, and instead it invented one.

  Judged by its device, or failing that its Installed apps entry, and not by its service key.
  PawnIO's own uninstaller removes the files, the Installed apps entry and the device, and
  leaves the service key behind until the next restart, so the key said "installed" about a
  driver that had been removed. Windows lists the devices a driver is serving under the
  service's Enum key, one when it is installed and none after that removal. Pulse itself
  decides the same way; see Services\SensorDriver.cs. Both read from the 64-bit view
  explicitly; neither key is redirected, but saying so removes the question. }
function DriverIsInstalled(): Boolean;
var
  Devices: Cardinal;
begin
  Result := RegKeyExists(HKEY_LOCAL_MACHINE_64, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO');

  if not Result then
    if RegQueryDWordValue(HKEY_LOCAL_MACHINE_64, 'SYSTEM\CurrentControlSet\Services\PawnIO\Enum', 'Count', Devices) then
      Result := Devices > 0;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  DriverCode: Integer;
begin
  { The very last thing. Pulse uses the sensor driver, so it must not open while the step below
    may still be replacing it, which is when a program listed under [Run] would start. Only
    after an update: somebody installing Pulse silently on a hundred computers does not want it
    opening on them. }
  if (CurStep = ssDone) and Updating then
  begin
    ShowDone(100);
    Exec(ExpandConstant('{app}\Pulse.exe'), '', '', SW_SHOWNORMAL, ewNoWait, Code);
  end;

  if CurStep <> ssPostInstall then
    exit;
  FilesInstalled := True;

  { Only when chosen. Unticking it never removes a driver that is already here: another
    program may be using it, and the uninstaller is where removal is offered. }
  { An update remembers what was ticked when Pulse was installed, which may be long out of date:
    a driver removed since then, for FACEIT or any other reason, stays removed. One that is here
    is brought up to date. }
  if WizardIsTaskSelected('sensordriver') and (not IsPulseUpdating() or DriverIsInstalled()) then
  begin
    DriverWasThere := DriverIsInstalled();

    { Its own variable. This used to share Code with the startup task step below, which ran in
      between, so the failure message reported the startup task's exit code, usually 0, as the
      driver's. }
    DriverCode := InstallStep(ExpandConstant('{app}\PawnIO_setup.exe'), '-install -silent',
                              'Installing sensor driver...');

    { 3010 still means "in place, but not until you restart", which is worth passing on. }
    if DriverCode = 3010 then
      RebootWanted := True;

    { Judged on what is on the machine afterwards, not on what the installer said about it. }
    DriverFailed := not DriverIsInstalled();

    if not DriverWasThere and not DriverFailed then
      RegWriteDWordValue(HKEY_LOCAL_MACHINE_64, PulseKey, InstalledDriverValue, 1);
  end;

  { Registered through Pulse rather than schtasks so there is one definition of this task.
    The bare schtasks command line cannot express three settings that matter here, and it
    silently defaults all three the wrong way for an app meant to run all day: the task will
    not start on battery, Windows terminates it when the machine is unplugged, and Windows
    terminates it again after 72 hours of uptime. See Services\StartupTask.cs. }
  { Not in an update, for the same reason: starting with Windows may have been switched off in
    Pulse since. The task itself needs nothing, as it runs the same Pulse.exe. }
  if WizardIsTaskSelected('startupentry') and not IsPulseUpdating() then
  begin
    Code := InstallStep(ExpandConstant('{app}\Pulse.exe'), '--install-startup-task',
                        'Setting up startup...');
    if Code <> 0 then
      StartupFailed := True;
  end;

  { A MsgBox from [Code] appears even under /SILENT, so a quiet install would stop and wait for
    somebody who is not there. The failure still reaches Pulse's own log either way. }
  if WizardSilent() or Updating then
    exit;

  if DriverFailed then
    MsgBox('Pulse is installed, but the sensor driver is not on this computer.' + #13#10 + #13#10 +
           'CPU temperature, CPU power, CPU clock and CPU+GPU power will be unavailable until ' +
           'it is. Everything else works. You can install it later from Pulse by clicking one ' +
           'of those tiles.' + #13#10 + #13#10 +
           'Its installer exited with code ' + IntToStr(DriverCode) + '.',
           mbError, MB_OK);

  if StartupFailed then
    MsgBox('Pulse is installed, but starting with Windows could not be set up.' + #13#10 + #13#10 +
           'You can switch it on at any time from Pulse''s settings.',
           mbInformation, MB_OK);
end;

{ Puts a note under the task list on the tasks page, and unticks the driver for FACEIT players.

  Unticked only once and only when the driver is not already here, so a choice the user makes
  on this page is never undone by going Back and Next again, and a driver another program
  installed is not treated as something to avoid. }
procedure CurPageChanged(CurPageID: Integer);
var
  Faceit: Boolean;
begin
  PassOverPage(CurPageID);
  if CurPageID <> wpSelectTasks then
    exit;

  Faceit := FaceitInstalled();

  if not DriverChoiceMade then
  begin
    DriverChoiceMade := True;
    if Faceit and not DriverIsInstalled() then
    begin
      WizardSelectTasks('!sensordriver');
      UntickedForFaceit := True;
    end;
  end;

  if DriverNote = nil then
  begin
    DriverNote := TNewStaticText.Create(WizardForm);
    DriverNote.Parent := WizardForm.SelectTasksPage;
    DriverNote.AutoSize := False;
    DriverNote.WordWrap := True;
    DriverNote.Left := WizardForm.TasksList.Left;
    DriverNote.Width := WizardForm.TasksList.Width;
    DriverNote.Height := ScaleY(56);
    WizardForm.TasksList.Height := WizardForm.TasksList.Height - DriverNote.Height - ScaleY(8);
    DriverNote.Top := WizardForm.TasksList.Top + WizardForm.TasksList.Height + ScaleY(8);
  end;

  { Says what actually happened to the box above it. With FACEIT and a driver that is already
    here, the box stays ticked, because unticking it would not remove anything, and the honest
    thing to say is where removal is. }
  if UntickedForFaceit then
    DriverNote.Caption := 'FACEIT is installed on this PC. Its anti-cheat will not start while the ' +
                          'sensor driver is installed, so the driver is unticked. Pulse works ' +
                          'without it, and you can install it later from Pulse.'
  else if Faceit then
    DriverNote.Caption := 'FACEIT is installed on this PC, and the sensor driver already is too. ' +
                          'FACEIT''s anti-cheat will not start while the driver is installed. ' +
                          'Unticking this does not remove it; to play on FACEIT, remove PawnIO ' +
                          'from Installed apps in Windows Settings.'
  else
    DriverNote.Caption := 'FACEIT''s anti-cheat will not start while the sensor driver is installed. ' +
                          'If you play on FACEIT, untick it. Pulse works without it, and you can ' +
                          'install it later from Pulse.';
end;

{ Asked by Inno at the end. The driver package says 3010 when it is in place but wants a
  restart before it will load, and silently ignoring that leaves somebody with no sensor
  readings and no idea that a reboot is all it needs. }
function NeedRestart(): Boolean;
begin
  Result := RebootWanted and not Updating;   { an update never restarts anyone's PC }
end;

{ Stops Pulse's trace sessions, which outlive every process that touched them: frame capture,
  as below, and the one that counts network use.

  Pulse names its session PulseMonitor and reuses that one name, so a killed PresentMon leaves
  at most one behind and the next launch takes it over. After an uninstall there is no next
  launch, so it sits registered until the machine reboots, holding one of the few dozen slots
  Windows allows. Filling those is what stopped frame capture working machine wide, including
  for other tools, so leaving one behind on the way out is not a tidy way to go.

  Failure is ignored on purpose: there is usually no session to stop, and logman says so with a
  non zero exit code. }
procedure StopTraceSession();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\logman.exe'), 'stop PulseMonitor -ets',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\logman.exe'), 'stop PulseNetwork -ets',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  RemoveDriver: Boolean;
  Installed: Cardinal;
begin
  if CurUninstallStep = usUninstall then
  begin
    CloseRunningPulse();
    StopTraceSession();

    { A MsgBox created from [Code] is shown even under /SILENT and /SUPPRESSMSGBOXES, so an
      unattended uninstall would sit waiting for an answer nobody is there to give. Silent
      runs therefore skip the question and keep the driver, which is the safe default and
      matches what the visible dialog defaults to. }
    { Pulse installed it if this install recorded so. Then removal is the default, because
      leaving behind a kernel driver nobody asked for is not tidy. Otherwise its origin is not
      known, and the message does not pretend it is: every Pulse before 1.3.2 installed the
      driver without recording it, so "it was here before Pulse" would be false for most of the
      people reading it. Keeping it is the default then. Asked only when the driver is here. }
    if not RegQueryDWordValue(HKEY_LOCAL_MACHINE_64, PulseKey, InstalledDriverValue, Installed) then
      Installed := 0;

    if UninstallSilent() or not DriverIsInstalled() then
      RemoveDriver := False
    else if Installed = 1 then
      RemoveDriver :=
        MsgBox('Also remove the PawnIO sensor driver?' + #13#10 + #13#10 +
               'Pulse installed it. Other hardware monitoring applications can use it too, so ' +
               'choose No if one of them needs it.',
               mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDYES
    else
      RemoveDriver :=
        MsgBox('Also remove the PawnIO sensor driver?' + #13#10 + #13#10 +
               'Other hardware monitoring applications may use it, and removing it could stop ' +
               'them reading your sensors. Choose No if you are not sure.',
               mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;

    RegDeleteKeyIncludingSubkeys(HKEY_LOCAL_MACHINE_64, PulseKey);

    { Run here rather than from [UninstallRun] so the result can actually be checked. As an
      UninstallRun entry a failure was invisible, and the driver quietly stayed behind. }
    if RemoveDriver then
    begin
      if not Exec(ExpandConstant('{app}\PawnIO_setup.exe'), '-uninstall -silent',
                  '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
         or not SucceededOrNeedsReboot(ResultCode) then
      begin
        if not UninstallSilent() then
          MsgBox('The PawnIO sensor driver could not be removed automatically.' + #13#10 + #13#10 +
                 'You can remove it yourself from Installed apps in Windows Settings. Pulse ' +
                 'itself will still be uninstalled.',
                 mbInformation, MB_OK);
      end;
    end;
  end;
end;
