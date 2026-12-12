using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

ApplicationConfiguration.Initialize();
using var mutex = new Mutex(true, "Local\\WatchdogInternet2", out bool first);
if (!first) return;
Application.Run(new Watchdog());

class Settings {
 public int Interval {get;set;}=1;
 public int Offline {get;set;}=5;
 public int Recovery {get;set;}=3;
 public int NetworkGrace {get;set;}=15;
 public int Startup {get;set;}=60;
 public int Resume {get;set;}=30;
 public int Width {get;set;}=15;
 public int Height {get;set;}=10;
 public int Monitor {get;set;}=0;
 public bool NotifyLost {get;set;}=true;
 public bool NotifyRestored {get;set;}=true;
 public bool Sound {get;set;}=false;
 public bool Topmost {get;set;}=true;
}
class Watchdog : ApplicationContext {
 readonly string dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WatchdogInternet");
 readonly NotifyIcon tray=new();
 readonly System.Windows.Forms.Timer timer=new();
 readonly HttpClient http=new(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(2)};
 readonly Icon[] icons;
 readonly string[] urls={"https://www.google.com/generate_204","https://cp.cloudflare.com/generate_204","https://ya.ru/"};
 readonly ToolStripMenuItem status=new("Инициализация"){Enabled=false};
 Settings cfg=new();
 bool? state,candidate;
 bool busy,paused,suspended,ending;
 DateTime pauseUntil,quietUntil,networkUntil,candidateSince,offlineSince,lastCheck,lastTick;
 long checks; int epoch; string results="Нет данных", signature="";
 Form? popup; Form? dashboard; Label? dashboardText;
 readonly object logLock=new();
 string ConfigPath=>Path.Combine(dir,"config.json");
 string LogPath=>Path.Combine(dir,"watchdog.log");
 string HistoryPath=>Path.Combine(dir,"history.csv");
 public Watchdog(){
  Directory.CreateDirectory(dir);
  try {cfg=JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))??new();}catch{}
  icons=new[]{MakeIcon(Color.Gray),MakeIcon(Color.LimeGreen),MakeIcon(Color.Red),MakeIcon(Color.Gold),MakeIcon(Color.DodgerBlue)};
  var menu=new ContextMenuStrip(); menu.Items.Add(status);
  Add(menu,"Состояние сети",ShowDashboard); Add(menu,"Проверить сейчас",()=>{_=Tick();}); Add(menu,"Диагностика сети",()=>{_=Diagnose();});
  Add(menu,"История обрывов / CSV",()=>OpenFile(HistoryPath)); Add(menu,"Статистика",Statistics);
  var tests=new ToolStripMenuItem("Тест уведомлений"); tests.DropDownItems.Add("Красное",null,(_,_)=>Notify(false,DateTime.Now,true)); tests.DropDownItems.Add("Зелёное",null,(_,_)=>Notify(true,DateTime.Now.AddSeconds(-42),true)); menu.Items.Add(tests);
  var pause=new ToolStripMenuItem("Пауза"); foreach(int m in new[]{1,5,15,60,0}) {int n=m;pause.DropDownItems.Add(m==0?"До ручного включения":$"На {m} мин.",null,(_,_)=>Pause(n));} pause.DropDownItems.Add("Возобновить",null,(_,_)=>Reset(0));menu.Items.Add(pause);
  Add(menu,"Настройки",Configure); var auto=new ToolStripMenuItem("Запускать вместе с Windows"){Checked=IsAuto()};auto.Click+=(_,_)=>{try{SetAuto(!IsAuto());auto.Checked=IsAuto();}catch(Exception e){MessageBox.Show(e.Message);}};menu.Items.Add(auto);
  Add(menu,"Открыть журнал",()=>OpenFile(LogPath)); Add(menu,"О программе",()=>MessageBox.Show("WatchdogInternet 2.0\nМониторинг и диагностика сетевых подключений")); Add(menu,"Выход",()=>ExitThread());
  tray.ContextMenuStrip=menu;tray.Icon=icons[0];tray.Text="WatchdogInternet";tray.Visible=true;tray.DoubleClick+=(_,_)=>ShowDashboard();
  if(!File.Exists(HistoryPath))File.WriteAllText(HistoryPath,"start,end,seconds\n");
  Reset(cfg.Startup); signature=Signature();lastTick=DateTime.Now;
  timer.Interval=1000;timer.Tick+=async (_,_)=>await Tick();timer.Start();
  SystemEvents.PowerModeChanged+=Power;SystemEvents.SessionEnding+=Ending;Log("Запуск");
 }
 void Add(ContextMenuStrip m,string s,Action a)=>m.Items.Add(s,null,(_,_)=>a());
 [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
 static Icon MakeIcon(Color c){using var b=new Bitmap(32,32);using var g=Graphics.FromImage(b);g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;using var p=new Pen(c,3);g.DrawEllipse(p,3,3,26,26);g.DrawEllipse(p,10,3,12,26);g.DrawLine(p,4,16,28,16);var h=b.GetHicon();var i=(Icon)Icon.FromHandle(h).Clone();DestroyIcon(h);return i;}
 void Log(string s){lock(logLock){try{if(File.Exists(LogPath)&&new FileInfo(LogPath).Length>5_000_000)File.Move(LogPath,LogPath+".old",true);File.AppendAllText(LogPath,$"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {s}\n");}catch{}}}
 void Reset(int seconds){epoch++;paused=false;state=candidate=null;quietUntil=DateTime.Now.AddSeconds(seconds);networkUntil=DateTime.MinValue;popup?.Close();SetStatus(0,"Инициализация");}
 void Pause(int minutes){epoch++;paused=true;pauseUntil=minutes==0?DateTime.MaxValue:DateTime.Now.AddMinutes(minutes);popup?.Close();SetStatus(4,"Пауза");}
 void Power(object? s,PowerModeChangedEventArgs e){if(e.Mode==PowerModes.Suspend){suspended=true;epoch++;}else if(e.Mode==PowerModes.Resume){suspended=false;resumePending=true;}}
 volatile bool resumePending;
 void Ending(object? s,SessionEndingEventArgs e){ending=true;}
 static string Signature(){try{return string.Join("|",NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up).Select(n=>{var p=n.GetIPProperties();return n.Id+":"+string.Join(",",p.UnicastAddresses.Select(a=>a.Address))+":"+string.Join(",",p.GatewayAddresses.Select(a=>a.Address))+":"+string.Join(",",p.DnsAddresses);}).OrderBy(x=>x));}catch{return "";}}
 async Task<string> Probe(string url){try{var sw=Stopwatch.StartNew();using var r=await http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead);bool ok=(int)r.StatusCode==(url.Contains("ya.ru")?200:204);return ok?$"OK {sw.ElapsedMilliseconds} ms":$"HTTP {(int)r.StatusCode}";}catch{return "FAIL";}}
 async Task Tick(){
  if(busy||ending||suspended)return;var now=DateTime.Now;
  if(resumePending||(now-lastTick).TotalSeconds>30){resumePending=false;Reset(cfg.Resume);}lastTick=now;
  if(paused){if(now<pauseUntil)return;Reset(0);}
  busy=true;int version=epoch;
  try{
   var sig=Signature();if(sig!=signature){signature=sig;networkUntil=now.AddSeconds(cfg.NetworkGrace);Log("Изменение сетевой конфигурации");}
   var r=await Task.WhenAll(urls.Select(Probe));if(version!=epoch||ending||suspended)return;
   now=DateTime.Now;lastCheck=now;checks++;results=string.Join("\n",urls.Zip(r,(u,v)=>u+" — "+v));bool online=r.Any(x=>x.StartsWith("OK"));
   if(candidate!=online){candidate=online;candidateSince=now;}
   var elapsed=(now-candidateSince).TotalSeconds;
   if(now<quietUntil){SetStatus(0,"Инициализация");return;}
   if(state!=online && elapsed >= (online?cfg.Recovery:cfg.Offline) && (online||now>=networkUntil || elapsed>=Math.Max(cfg.NetworkGrace,cfg.Offline))){
    bool? old=state;state=online;
    if(!online){offlineSince=candidateSince;Log("Интернет отсутствует");if(old!=null){if(cfg.NotifyLost)Notify(false,offlineSince);_=Diagnose(false);}}
    else if(old==false){var duration=Math.Max(0,(now-offlineSince).TotalSeconds);File.AppendAllText(HistoryPath,$"{offlineSince:O},{now:O},{(long)duration}\n");Log($"Интернет восстановлен: {duration:F0} сек.");popup?.Close();if(cfg.NotifyRestored)Notify(true,offlineSince);}
    else Log("Начальное состояние: интернет доступен");
   }
   if(state==null)SetStatus(0,"Инициализация");else if(state!=online)SetStatus(3,"Проверка / переключение сети");else SetStatus(state==true?1:2,state==true?"Интернет доступен":"Интернет отсутствует");
  }catch(Exception e){Log(e.Message);}finally{busy=false;timer.Interval=Math.Max(1,cfg.Interval)*1000;}
 }
 void SetStatus(int i,string text){tray.Icon=icons[i];status.Text=text;tray.Text=$"WatchdogInternet: {text}\n{lastCheck:HH:mm:ss}";if(dashboardText!=null&&!dashboardText.IsDisposed)dashboardText.Text=$"{text}\nПоследняя проверка: {lastCheck:HH:mm:ss}\nПроверок: {checks}\n\n{results}";}
 [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point p,uint flags);
 [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr h,int type,out uint x,out uint y);
 void Notify(bool online,DateTime started,bool test=false){popup?.Close();var screens=Screen.AllScreens.OrderBy(s=>int.TryParse(new string(s.DeviceName.Where(char.IsDigit).ToArray()),out int n)?n:0).ToArray();var screen=cfg.Monitor==0?screens.Last():screens.FirstOrDefault(s=>s.DeviceName.EndsWith("DISPLAY"+cfg.Monitor))??screens.Last();var area=screen.WorkingArea;uint dx=96,dy=96;try{if(GetDpiForMonitor(MonitorFromPoint(new Point(area.Left+1,area.Top+1),2),2,out dx,out dy)!=0||dx==0||dy==0)dx=dy=96;}catch{dx=dy=96;}
  int w=Math.Min(area.Width-20,(int)(cfg.Width*dx/2.54)),h=Math.Min(area.Height-20,(int)(cfg.Height*dy/2.54));
  var f=new PassiveForm{FormBorderStyle=FormBorderStyle.None,ShowInTaskbar=false,TopMost=cfg.Topmost,StartPosition=FormStartPosition.Manual,Bounds=new Rectangle(area.Right-w-10,area.Bottom-h-10,w,h),BackColor=online?Color.SeaGreen:Color.Firebrick,ForeColor=Color.White};popup=f;
  var close=new Button{Text="×",Width=40,Height=35,FlatStyle=FlatStyle.Flat,Anchor=AnchorStyles.Top|AnchorStyles.Right,Location=new Point(w-45,5),ForeColor=Color.White};close.Click+=(_,_)=>f.Close();f.Controls.Add(close);
  var label=new Label{Text=(test?"ТЕСТ\n":"")+(online?"ИНТЕРНЕТ ВОССТАНОВЛЕН":"ИНТЕРНЕТ ПРОПАЛ"),Font=new Font("Segoe UI",20,FontStyle.Bold),TextAlign=ContentAlignment.MiddleCenter,Bounds=new Rectangle(10,45,w-20,h/2-35)};f.Controls.Add(label);
  var duration=new Label{Font=new Font("Segoe UI",25,FontStyle.Bold),TextAlign=ContentAlignment.MiddleCenter,Bounds=new Rectangle(10,h/2,w-20,h/2-10)};f.Controls.Add(duration);var t=new System.Windows.Forms.Timer{Interval=1000};void Update()=>duration.Text=TimeSpan.FromSeconds(Math.Max(0,(DateTime.Now-started).TotalSeconds)).ToString(@"d\.hh\:mm\:ss");Update();if(!online){t.Tick+=(_,_)=>Update();t.Start();}f.FormClosed+=(_,_)=>{t.Dispose();if(popup==f)popup=null;};f.Show();if(cfg.Sound)System.Media.SystemSounds.Exclamation.Play();
 }
 void ShowDashboard(){if(dashboard!=null&&!dashboard.IsDisposed){dashboard.Activate();return;}dashboard=new Form{Text="WatchdogInternet — состояние сети",Size=new Size(650,300)};dashboardText=new Label{Dock=DockStyle.Fill,Padding=new Padding(15),Font=new Font("Segoe UI",11)};dashboard.Controls.Add(dashboardText);dashboardText.Text=$"{status.Text}\nПроверок: {checks}\n{results}";dashboard.Show();}
 async Task Diagnose(bool show=true){var text=await Task.Run(()=>{var lines=new List<string>();foreach(var command in new[]{"ipconfig /all","route print -4","ping -n 1 -w 1000 1.1.1.1","nslookup ya.ru"}){try{var p=new Process{StartInfo=new ProcessStartInfo("cmd.exe","/c "+command){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true}};p.Start();var output=p.StandardOutput.ReadToEndAsync();var err=p.StandardError.ReadToEndAsync();if(!p.WaitForExit(6000))p.Kill(true);lines.Add(command+"\n"+output.GetAwaiter().GetResult()+err.GetAwaiter().GetResult());p.Dispose();}catch(Exception e){lines.Add(e.Message);}}return string.Join("\n",lines);});var path=Path.Combine(dir,"diagnostics.txt");try{File.AppendAllText(path,$"\n{DateTime.Now:O}\n{text}\n");if(show)OpenFile(path);}catch(Exception e){Log(e.Message);}}
 void Statistics(){try{var rows=File.ReadLines(HistoryPath).Skip(1).Select(l=>l.Split(',')).Where(a=>a.Length==3&&DateTime.TryParse(a[1],out _)&&long.TryParse(a[2],out _)).ToArray();var lines=new List<string>();foreach(var days in new[]{1,7,30,0}){var subset=rows.Where(a=>days==0||DateTime.Parse(a[1])>=DateTime.Now.AddDays(-days)).ToArray();lines.Add($"{(days==0?"Всё время":days+" дн.")}: {subset.Length} обрывов, {TimeSpan.FromSeconds(subset.Sum(a=>long.Parse(a[2])))} простоя");}MessageBox.Show(string.Join("\n",lines),"Завершённые обрывы");}catch(Exception e){MessageBox.Show(e.Message);}}
 void Configure(){using var f=new Form{Text="Настройки WatchdogInternet",Size=new Size(520,590),StartPosition=FormStartPosition.CenterScreen};var panel=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false,AutoScroll=true,Padding=new Padding(10)};f.Controls.Add(panel);var actions=new List<Action>();void Num(string name,int val,int min,int max,Action<int> set){var row=new FlowLayoutPanel{Width=460,Height=30};row.Controls.Add(new Label{Text=name,Width=330});var n=new NumericUpDown{Minimum=min,Maximum=max,Value=Math.Clamp(val,min,max),Width=90};row.Controls.Add(n);panel.Controls.Add(row);actions.Add(()=>set((int)n.Value));}void Flag(string name,bool val,Action<bool> set){var c=new CheckBox{Text=name,Checked=val,Width=450};panel.Controls.Add(c);actions.Add(()=>set(c.Checked));}
 Num("Интервал проверки, сек.",cfg.Interval,1,60,v=>cfg.Interval=v);Num("Задержка обрыва",cfg.Offline,1,120,v=>cfg.Offline=v);Num("Подтверждение восстановления",cfg.Recovery,1,60,v=>cfg.Recovery=v);Num("Ожидание при смене сети",cfg.NetworkGrace,1,120,v=>cfg.NetworkGrace=v);Num("Тихий запуск",cfg.Startup,0,180,v=>cfg.Startup=v);Num("После сна",cfg.Resume,0,180,v=>cfg.Resume=v);Num("Ширина, см",cfg.Width,5,40,v=>cfg.Width=v);Num("Высота, см",cfg.Height,5,30,v=>cfg.Height=v);Num("Монитор (0 — последний)",cfg.Monitor,0,32,v=>cfg.Monitor=v);Flag("Уведомление об обрыве",cfg.NotifyLost,v=>cfg.NotifyLost=v);Flag("Уведомление о восстановлении",cfg.NotifyRestored,v=>cfg.NotifyRestored=v);Flag("Звук",cfg.Sound,v=>cfg.Sound=v);Flag("Поверх окон",cfg.Topmost,v=>cfg.Topmost=v);var save=new Button{Text="Сохранить",Width=150,DialogResult=DialogResult.OK};panel.Controls.Add(save);if(f.ShowDialog()==DialogResult.OK){foreach(var a in actions)a();File.WriteAllText(ConfigPath,JsonSerializer.Serialize(cfg,new JsonSerializerOptions{WriteIndented=true}));}}
 void OpenFile(string path){try{if(!File.Exists(path))File.WriteAllText(path,"");Process.Start(new ProcessStartInfo(path){UseShellExecute=true});}catch(Exception e){MessageBox.Show(e.Message);}}
 const string RunKey=@"Software\Microsoft\Windows\CurrentVersion\Run";
 bool IsAuto(){using var k=Registry.CurrentUser.OpenSubKey(RunKey);return k?.GetValue("WatchdogInternet")!=null;}
 void SetAuto(bool on){using var k=Registry.CurrentUser.CreateSubKey(RunKey);if(on)k.SetValue("WatchdogInternet","\""+Application.ExecutablePath+"\"");else k.DeleteValue("WatchdogInternet",false);}
 protected override void ExitThreadCore(){ending=true;timer.Stop();tray.Visible=false;tray.Dispose();popup?.Close();SystemEvents.PowerModeChanged-=Power;SystemEvents.SessionEnding-=Ending;foreach(var i in icons)i.Dispose();base.ExitThreadCore();}
}
class PassiveForm:Form{protected override bool ShowWithoutActivation=>true;}
