using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ReplayOverlay {
 // Фаза записи или буфера повтора из события: включился, выключился или промежуточное состояние.
 public enum OutputPhase { Other, Started, Stopped }
 public sealed class RecordStatus { public bool Active; public int DurationMs; }

 // Движок записи — программа, которая на самом деле захватывает и кодирует видео. Меню обращается к ней только через этот интерфейс.
 // Сейчас реализация одна: OBS Studio через obs-websocket (ObsEngine). Всё, что есть только в OBS (сцены, профили, фильтры,
 // источники и их настройки), пока идёт через Call — именно эту часть потом заменит свой движок.
 public interface IEngine : IDisposable {
  string Name{get;}
  bool Connected{get;}
  event Action<bool> ConnectionChanged;
  event Action<string> Status;
  event Action<bool,OutputPhase,string> RecordChanged; // идёт ли запись, фаза, файл (после остановки)
  event Action<bool,OutputPhase> ReplayChanged;
  event Action<string> ReplaySaved;                    // путь к сохранённому повтору
  event Action<string,bool> MuteChanged;               // источник звука, выключен ли
  event Action Exiting;                                // движок закрывается по желанию пользователя (не сбой)
  event Action<string,Dictionary<string,object>> Event; // все события движка как есть — для частей, завязанных на OBS
  void Start();

  // Процесс движка
  EngineHome Home{get;}
  bool IsRunning{get;}
  void Close();                                        // закрыть движок штатно
  void RemoveTrayIcon();                               // оставить в трее только значок меню
  List<string> VisibleWindows();                       // заголовки видимых окон движка (у скрытого их быть не должно)
  bool IsProcess(string exeName);                      // это процесс движка (для списков программ и звука)
  bool LaunchHidden(bool startReplay,string reason);   // запустить без окна, если ещё не запущен
  Task<bool> SelectPrimaryMonitor();

  // Запись
  Task<bool> ToggleRecord();                           // возвращает: идёт ли запись после переключения
  Task<RecordStatus> Record();
  Task<bool> IsStreaming();
  Task<bool> OutputsBusy();                            // запись, трансляция или виртуальная камера
  Task<string> RecordDirectory();
  Task SetRecordDirectory(string dir);

  // Мгновенный повтор
  Task<bool?> ReplayActive();                          // null — буфер повтора выключен в настройках движка
  Task StartReplay();
  Task StartReplayWhenReady();
  Task StopReplay();
  Task ToggleReplay();
  Task RestartReplay();
  Task WaitReplay(bool active);
  Task SaveReplay();
  Task<int> ReplayDuration();                          // секунды; 0 — неизвестно
  Task SetReplayDuration(int seconds);
  Task SetReplayPrefix(string prefix);

  // Снимок источника
  Task SaveScreenshot(string source,string file,bool jpeg,int quality);

  // Звук
  Task<string> DefaultMic();                           // "" — микрофон не выбран
  Task<bool> IsMuted(string input);
  Task SetMuted(string input,bool muted);
  Task<bool> ToggleMute(string input);                 // возвращает: выключен ли после переключения
  Task<double> VolumeDb(string input);                 // исключение — у источника нет звука
  Task SetVolumeDb(string input,double db);            // −∞ — тишина
  Task<int> SyncOffset(string input);
  Task SetSyncOffset(string input,int ms);

  // Состояние
  Task<StatsSample> Stats();
  Task<string> Version();
  Task<Dictionary<string,object>> Call(string request,Dictionary<string,object> data=null);
 }

 // Где живёт движок: своя портативная копия OBS Studio в папке «engine» рядом с меню (её ставит установщик).
 public sealed class EngineHome {
  public string Name="движок записи";
  public string Root,Executable;
  public string ProcessName="obs64";
  public string HiddenArgs="--portable --disable-updater --minimize-to-tray --disable-shutdown-check";
  // Qt minimal does not create native windows or a tray icon. Scope it to the child.
  public ProcessStartInfo HiddenStart(bool replay){
   var info=new ProcessStartInfo(Executable,HiddenArgs+(replay?" --startreplaybuffer":"")){
    WorkingDirectory=Path.GetDirectoryName(Executable),WindowStyle=ProcessWindowStyle.Hidden,UseShellExecute=false,CreateNoWindow=true};
   info.EnvironmentVariables["QT_QPA_PLATFORM"]="minimal";
   info.EnvironmentVariables["QT_STYLE_OVERRIDE"]="Fusion";
   return info;
  }
  public string PreferredFolder;                       // папка записей для нового профиля (прежняя папка пользователя)
  public string ConfigRoot{get{return Path.Combine(Root,@"config\obs-studio");}}
  public string WebSocketConfig{get{return Path.Combine(ConfigRoot,@"plugin_config\obs-websocket\config.json");}}
  public bool Installed{get{return File.Exists(Executable);}}
  public static EngineHome OwnCopy(string root){return new EngineHome{Root=root,Executable=Path.Combine(root,@"bin\64bit\obs64.exe")};}
  public static EngineHome Find(){return OwnCopy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"engine"));}
  // Свою копию узнаём по пути: рядом может работать OBS пользователя с тем же именем процесса.
  // Путь читается с минимальными правами — так он доступен и у копии, запущенной с правами администратора.
  public Process[] Running(){
   return Process.GetProcessesByName(ProcessName).Where(p=>string.Equals(ImagePath(p.Id),Executable,StringComparison.OrdinalIgnoreCase)).ToArray();}
  [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
  [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
  [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h,int flags,System.Text.StringBuilder s,ref int size);
  static string ImagePath(int pid){
   IntPtr h=OpenProcess(0x1000,false,pid);if(h==IntPtr.Zero)return null; // PROCESS_QUERY_LIMITED_INFORMATION
   try{var s=new System.Text.StringBuilder(1024);int n=s.Capacity;return QueryFullProcessImageName(h,0,s,ref n)?s.ToString():null;}finally{CloseHandle(h);}}
 }

 static class EngineWindows {
  const uint NimDelete=2;
  const uint QtTrayIconId=0;
  // NOTIFYICONDATAW_V1_SIZE: для NIM_DELETE нужны только HWND и идентификатор.
  [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
  struct TrayIconData {
   public int Size;
   public IntPtr Window;
   public uint Id,Flags,CallbackMessage;
   public IntPtr Icon;
   [MarshalAs(UnmanagedType.ByValTStr,SizeConst=64)] public string Tip;
  }
  [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint message,ref TrayIconData data);
  [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PostMessage(IntPtr h,uint msg,IntPtr w,IntPtr l);
  delegate bool EnumProc(IntPtr h,IntPtr l);
  [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f,IntPtr l);
  [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h,out int pid);
  [System.Runtime.InteropServices.DllImport("user32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)] static extern int GetWindowText(IntPtr h,System.Text.StringBuilder s,int n);
  // Главное окно OBS скрыто, поэтому Process.MainWindowHandle его не видит: ищем окно процесса с заголовком «OBS …».
  [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  public static void RemoveTrayIcon(int pid){
   var title=new System.Text.StringBuilder(64);
   EnumWindows((h,l)=>{
    int owner;GetWindowThreadProcessId(h,out owner);
    if(owner!=pid)return true;
    GetWindowText(h,title,title.Capacity);
    if(title.ToString()=="QTrayIconMessageWindow"){
     var icon=new TrayIconData{Size=Marshal.SizeOf(typeof(TrayIconData)),Window=h,Id=QtTrayIconId};
     Shell_NotifyIcon(NimDelete,ref icon);
    }
    return true;
   },IntPtr.Zero);}
  // Видимые окна процесса движка: у скрытого движка их быть не должно — появилось, значит OBS что-то спрашивает или сообщает.
  public static List<string> VisibleTitles(int pid){
   var list=new List<string>();
   EnumWindows((h,l)=>{int id;GetWindowThreadProcessId(h,out id);if(id==pid&&IsWindowVisible(h)){var sb=new System.Text.StringBuilder(256);GetWindowText(h,sb,256);list.Add(sb.ToString());}return true;},IntPtr.Zero);
   return list;}
  [DllImport("user32.dll")]static extern bool PostThreadMessage(int thread,uint msg,IntPtr w,IntPtr l);
  public static bool Close(int pid){
   IntPtr main=IntPtr.Zero;
   EnumWindows((h,l)=>{int id;GetWindowThreadProcessId(h,out id);if(id==pid){var sb=new System.Text.StringBuilder(256);GetWindowText(h,sb,256);if(sb.ToString().StartsWith("OBS ")){main=h;return false;}}return true;},IntPtr.Zero);
   if(main!=IntPtr.Zero)return PostMessage(main,0x10,IntPtr.Zero,IntPtr.Zero);
   // Qt minimal has no HWND. WM_QUIT on the main event loop lets OBS finalize outputs.
   try{
    using(var p=Process.GetProcessById(pid)){
     var first=p.Threads.Cast<ProcessThread>().OrderBy(t=>t.StartTime).First();
     return PostThreadMessage(first.Id,0x12,IntPtr.Zero,IntPtr.Zero);
    }
   }catch(Exception){return false;}
  }
 }

 // Движок OBS Studio: запросы obs-websocket v5 и их события.
 public sealed class ObsEngine : IEngine {
  readonly EngineHome home; readonly ObsClient client;
  readonly SemaphoreSlim monitorGate=new SemaphoreSlim(1,1);
  readonly Func<string,Dictionary<string,object>,Task<Dictionary<string,object>>> fake;
  public ObsEngine(EngineHome home){this.home=home;client=new ObsClient{ConfigFile=home.WebSocketConfig};
   ObsConfig.Root=home.ConfigRoot; // журналы, профиль и кодировщики читаются из папки движка
   client.ConnectionChanged+=c=>{var h=ConnectionChanged;if(h!=null)h(c);};
   client.Status+=s=>{var h=Status;if(h!=null)h(s);};
   client.EventReceived+=Deliver;}
  // Для проверок: ответы на запросы задаёт тест, события подаются через Deliver.
  public ObsEngine(Func<string,Dictionary<string,object>,Task<Dictionary<string,object>>> fakeCall){home=EngineHome.Find();fake=fakeCall;}

  public string Name{get{return home.Name;}}
  public bool Connected{get{return fake!=null||client.Connected;}}
  public event Action<bool> ConnectionChanged;
  public event Action<string> Status;
  public event Action<bool,OutputPhase,string> RecordChanged;
  public event Action<bool,OutputPhase> ReplayChanged;
  public event Action<string> ReplaySaved;
  public event Action<string,bool> MuteChanged;
  public event Action Exiting;
  public event Action<string,Dictionary<string,object>> Event;
  public void Start(){if(client!=null)client.Start();}
  public void Dispose(){if(client!=null)client.Dispose();}

  static OutputPhase Phase(Dictionary<string,object> d){string s=Json.Str(d,"outputState");return s=="OBS_WEBSOCKET_OUTPUT_STARTED"?OutputPhase.Started:s=="OBS_WEBSOCKET_OUTPUT_STOPPED"?OutputPhase.Stopped:OutputPhase.Other;}
  // Событие OBS: сначала понятное меню (запись, повтор, звук, выход), затем как есть — для частей, завязанных на OBS.
  public void Deliver(string type,Dictionary<string,object> d){
   if(type=="RecordStateChanged"){var h=RecordChanged;if(h!=null)h(Json.Bool(d,"outputActive"),Phase(d),Json.Str(d,"outputPath"));}
   else if(type=="ReplayBufferStateChanged"){var h=ReplayChanged;if(h!=null)h(Json.Bool(d,"outputActive"),Phase(d));}
   else if(type=="ReplayBufferSaved"){var h=ReplaySaved;if(h!=null)h(Json.Str(d,"savedReplayPath"));}
   else if(type=="InputMuteStateChanged"){var h=MuteChanged;if(h!=null)h(Json.Str(d,"inputName"),Json.Bool(d,"inputMuted"));}
   else if(type=="ExitStarted"){var h=Exiting;if(h!=null)h();}
   var all=Event;if(all!=null)all(type,d);}

  public Task<Dictionary<string,object>> Call(string request,Dictionary<string,object> data=null){return fake!=null?fake(request,data??Json.D()):client.Call(request,data);}

  // ——— Процесс ———
  public EngineHome Home{get{return home;}}
  public bool IsRunning{get{return home.Running().Length>0;}}
  // Ждём до 5 с, чтобы следующий запуск меню не застал копию на выходе (тогда новая не запустится, а старая вот-вот закроется).
  // Копию с правами администратора закрывает задача «Close engine»: её окно не принимает WM_CLOSE от меню.
  public List<string> VisibleWindows(){var l=new List<string>();foreach(var p in home.Running())l.AddRange(EngineWindows.VisibleTitles(p.Id));return l;}
  public void RemoveTrayIcon(){foreach(var p in home.Running())using(p)EngineWindows.RemoveTrayIcon(p.Id);}
  public const string NotInstalled="Движок записи не установлен — запустите установщик "+Brand.Name+" ещё раз";
  public void Close(){foreach(var p in home.Running()){try{
    bool asked=EngineWindows.Close(p.Id);
    if(!asked&&EngineTasks.Installed())asked=EngineTasks.Run(EngineTasks.Stop);
    if(!asked){Log.Write("Движок записи не удалось попросить закрыться");continue;}
    Log.Write("Движок записи закрывается");if(!p.WaitForExit(5000))Log.Write("Движок записи закрывается дольше 5 с");}
   catch(Exception ex){Log.Write("Движок не закрыт: "+ex.Message);}}}
  // Для задачи «Close engine» (тот же уровень прав, что у движка): закрыть копию и дождаться выхода.
  public static int CloseHere(EngineHome home){int left=0;foreach(var p in home.Running()){if(EngineWindows.Close(p.Id)&&p.WaitForExit(10000))continue;left++;}return left;}
  public bool IsProcess(string exeName){return string.Equals(exeName,home.ProcessName,StringComparison.OrdinalIgnoreCase)||string.Equals(exeName,"obs32",StringComparison.OrdinalIgnoreCase);}
  public bool LaunchHidden(bool startReplay,string reason){
   if(IsRunning)return false;string exe=home.Executable;
   if(!home.Installed){Log.Write("Движок записи не установлен: нет "+exe);var h=Status;if(h!=null)h(NotInstalled);return false;}
   try{foreach(string line in EngineSetup.Prepare(home,home.PreferredFolder))Log.Write(line);}catch(Exception ex){Log.Write("Движок записи не подготовлен: "+ex.Message);return false;}
   int stale=ObsConfig.ClearCrashSentinels();if(stale>0)Log.Write("Сняты признаки прошлого сбоя движка ("+stale+"), чтобы он не ждал ответа в скрытом окне");
   // Есть задачи Планировщика — движок запускается с правами администратора (повышенный приоритет на видеокарте).
   // Повтор задача сама не включает: его включает меню после подключения.
   if(EngineTasks.Installed()){
    if(EngineTasks.Run(EngineTasks.Start)){Log.Write("Движок записи запущен с приоритетом на видеокарте ("+reason+")");return true;}
    Log.Write("Задача Планировщика не запустила движок — запускаю обычным способом");}
   try{using(Process.Start(home.HiddenStart(startReplay))){}Log.Write("Движок записи запущен ("+reason+")");return true;}
   catch(Exception ex){Log.Write("Не удалось запустить движок записи: "+ex.Message);return false;}}


  // Меняем только выбор экрана, поэтому сцены, фильтры, исключения и запись продолжают работать.
  public async Task<bool> SelectPrimaryMonitor(){
   await monitorGate.WaitAsync();
   try{
    var list=await Call("GetInputList",Json.D("inputKind","monitor_capture"));
    object raw;
    if(!list.TryGetValue("inputs",out raw)||!(raw is object[])||
     !((object[])raw).Any(o=>Json.Str(Json.Obj(o),"inputName")==EngineSetup.ScreenSource))return false;
    var input=await Call("GetInputSettings",Json.D("inputName",EngineSetup.ScreenSource));
    var settings=Json.Obj(input["inputSettings"]);
    string primary=EngineSetup.PrimaryMonitorId();
    if(primary.Length==0||primary==Json.Str(settings,"monitor_id"))return false;
    await Call("SetInputSettings",Json.D("inputName",EngineSetup.ScreenSource,"inputSettings",Json.D("monitor_id",primary),"overlay",true));
    return true;
   }finally{monitorGate.Release();}
  }

  // ——— Запись ———
  public async Task<bool> ToggleRecord(){return Json.Bool(await Call("ToggleRecord"),"outputActive");}
  public async Task<RecordStatus> Record(){var r=await Call("GetRecordStatus");return new RecordStatus{Active=Json.Bool(r,"outputActive"),DurationMs=Json.Int(r,"outputDuration")};}
  public async Task<bool> IsStreaming(){return Json.Bool(await Call("GetStreamStatus"),"outputActive");}
  public async Task<bool> OutputsBusy(){
   var rec=Call("GetRecordStatus");
   var stream=Call("GetStreamStatus");
   if(Json.Bool(await rec,"outputActive")||Json.Bool(await stream,"outputActive"))return true;
   try{return Json.Bool(await Call("GetVirtualCamStatus"),"outputActive");}
   catch(InvalidOperationException ex){
    if(!ex.Message.EndsWith("(604)"))throw;
    return false; // В портативной установке драйвера виртуальной камеры может не быть.
   }
  }
  public async Task<string> RecordDirectory(){return Json.Str(await Call("GetRecordDirectory"),"recordDirectory").Replace('/','\\');}
  public Task SetRecordDirectory(string dir){return Call("SetRecordDirectory",Json.D("recordDirectory",dir.Replace('\\','/')));}

  // ——— Повтор ———
  public async Task<bool?> ReplayActive(){
   Dictionary<string,object> r;try{r=await Call("GetReplayBufferStatus");}catch(InvalidOperationException){return null;} // буфер выключен в настройках OBS
   return Json.Bool(r,"outputActive");}
  public Task StartReplay(){return Call("StartReplayBuffer");}
  public Task StopReplay(){return Call("StopReplayBuffer");}
  public Task ToggleReplay(){return Call("ToggleReplayBuffer");}
  public Task SaveReplay(){return Call("SaveReplayBuffer");}
  // После перезагрузки профиля буфер готов не сразу: OBS отвечает «недоступен» (604) — пробуем до 5 секунд.
  public async Task StartReplayWhenReady(){for(int i=0;;i++){try{await StartReplay();break;}catch(InvalidOperationException ex){if(!ex.Message.EndsWith("(604)")||i>=20)throw;}await Task.Delay(250);}await WaitReplay(true);}
  public async Task RestartReplay(){await StopReplay();await WaitReplay(false);await StartReplay();await WaitReplay(true);}
  public async Task WaitReplay(bool active){for(int i=0;i<100;i++){var s=await Call("GetReplayBufferStatus");if(Json.Bool(s,"outputActive")==active)return;await Task.Delay(100);}throw new TimeoutException("Буфер не перешёл в ожидаемое состояние");}
  // Параметры повтора лежат в разделе вывода профиля: простой режим — SimpleOutput, расширенный — AdvOut.
  async Task<string> OutputSection(){return Json.Str(await Call("GetProfileParameter",Json.D("parameterCategory","Output","parameterName","Mode")),"parameterValue")=="Simple"?"SimpleOutput":"AdvOut";}
  public async Task<int> ReplayDuration(){int v;return int.TryParse(Json.Str(await Call("GetProfileParameter",Json.D("parameterCategory",await OutputSection(),"parameterName","RecRBTime")),"parameterValue"),out v)?v:0;}
  public async Task SetReplayDuration(int seconds){await Call("SetProfileParameter",Json.D("parameterCategory",await OutputSection(),"parameterName","RecRBTime","parameterValue",seconds.ToString()));}
  public async Task SetReplayPrefix(string prefix){await Call("SetProfileParameter",Json.D("parameterCategory",await OutputSection(),"parameterName","RecRBPrefix","parameterValue",prefix));}

  // ——— Снимок ———
  public Task SaveScreenshot(string source,string file,bool jpeg,int quality){
   var req=Json.D("sourceName",source,"imageFormat",jpeg?"jpg":"png","imageFilePath",file);if(jpeg)req["imageCompressionQuality"]=quality;return Call("SaveSourceScreenshot",req);}

  // ——— Звук ———
  public async Task<string> DefaultMic(){return Json.Str(await Call("GetSpecialInputs"),"mic1");}
  public async Task<bool> IsMuted(string input){return Json.Bool(await Call("GetInputMute",Json.D("inputName",input)),"inputMuted");}
  public Task SetMuted(string input,bool muted){return Call("SetInputMute",Json.D("inputName",input,"inputMuted",muted));}
  public async Task<bool> ToggleMute(string input){return Json.Bool(await Call("ToggleInputMute",Json.D("inputName",input)),"inputMuted");}
  public async Task<double> VolumeDb(string input){var v=await Call("GetInputVolume",Json.D("inputName",input));object db;return v.TryGetValue("inputVolumeDb",out db)&&db!=null?Convert.ToDouble(db,System.Globalization.CultureInfo.InvariantCulture):-100;}
  public Task SetVolumeDb(string input,double db){return Call("SetInputVolume",double.IsNegativeInfinity(db)?Json.D("inputName",input,"inputVolumeMul",0):Json.D("inputName",input,"inputVolumeDb",db));}
  public async Task<int> SyncOffset(string input){return Json.Int(await Call("GetInputAudioSyncOffset",Json.D("inputName",input)),"inputAudioSyncOffset");}
  public Task SetSyncOffset(string input,int ms){return Call("SetInputAudioSyncOffset",Json.D("inputName",input,"inputAudioSyncOffset",ms));}

  // ——— Состояние ———
  public async Task<StatsSample> Stats(){return StatsSample.From(await Call("GetStats"));}
  public async Task<string> Version(){var v=await Call("GetVersion");return "OBS "+Json.Str(v,"obsVersion")+", obs-websocket "+Json.Str(v,"obsWebSocketVersion");}
 }
}
