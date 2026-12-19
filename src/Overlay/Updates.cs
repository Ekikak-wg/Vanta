using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace ReplayOverlay {
 sealed class VantaRelease {
  public Version Version { get; private set; }
  public string Notes { get; private set; }
  readonly Uri downloadUrl;
  readonly string sha256;
  readonly long size;
  static readonly Uri Latest=new Uri("https://api.github.com/repos"+new Uri(Brand.Repo).AbsolutePath+"/releases/latest");

  VantaRelease(Version version,string notes,Uri url,string digest,long size){
   Version=version;Notes=notes;downloadUrl=url;sha256=digest;this.size=size;
  }

  public static VantaRelease Check(Version installed){
   string json;
   using(var response=Get(Latest,false))
   using(var reader=new StreamReader(response.GetResponseStream(),Encoding.UTF8))
    json=reader.ReadToEnd();
   return Parse(json,installed);
  }

  internal static VantaRelease Parse(string json,Version installed){
   var release=Json.Decode(json);
   if(Json.Bool(release,"draft")||Json.Bool(release,"prerelease"))return null;
   string tag=Json.Str(release,"tag_name");
   Version version;
   if(!Version.TryParse(tag.StartsWith("v",StringComparison.OrdinalIgnoreCase)?tag.Substring(1):tag,out version)||version.Build<0)
    throw new InvalidDataException("У последнего релиза Vanta не удалось прочитать номер версии.");
   if(Complete(version)<=Complete(installed))return null;

   object raw;
   var assets=release.TryGetValue("assets",out raw)?raw as object[]:null;
   var asset=(assets??new object[0]).Select(Json.Obj).FirstOrDefault(a=>Json.Str(a,"name")==Brand.Setup&&Json.Str(a,"state")=="uploaded");
   string expected=Brand.Repo+"/releases/download/"+Uri.EscapeDataString(tag)+"/"+Brand.Setup;
   long length;
   if(asset==null||Json.Str(asset,"browser_download_url")!=expected||
    !long.TryParse(Json.Str(asset,"size"),NumberStyles.None,CultureInfo.InvariantCulture,out length)||length<=0)
    throw new InvalidDataException("В новом релизе GitHub пока нет установщика Vanta.");
   string digest=Json.Str(asset,"digest");
   if(!Regex.IsMatch(digest,@"\Asha256:[0-9a-f]{64}\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
    throw new InvalidDataException("У установщика в релизе GitHub нет контрольной суммы SHA-256.");

   string notes=Json.Str(release,"body").Trim();
   if(notes.Length==0)notes="Автор релиза не добавил описание изменений.";
   return new VantaRelease(version,notes,new Uri(expected),digest.Substring(7),length);
  }

  static Version Complete(Version version){
   return new Version(version.Major,version.Minor,Math.Max(0,version.Build),Math.Max(0,version.Revision));
  }

  public string Download(string folder){
   Directory.CreateDirectory(folder);
   string installer=Path.Combine(folder,Brand.Setup),partial=installer+".part";
   if(ValidInstaller(installer))return installer;

   try{
    using(var response=Get(downloadUrl,true))
    using(var source=response.GetResponseStream())
    using(var file=File.Create(partial)){
     var buffer=new byte[65536];
     int read;long total=0;
     while((read=source.Read(buffer,0,buffer.Length))>0){
      total+=read;
      if(total>size)throw new InvalidDataException("Размер установщика отличается от указанного на GitHub.");
      file.Write(buffer,0,read);
     }
    }
    if(!ValidInstaller(partial))throw new InvalidDataException("Установщик не прошёл проверку размера, SHA-256 или версии.");
    if(File.Exists(installer))File.Replace(partial,installer,null);
    else File.Move(partial,installer);
    return installer;
   }finally{
    if(File.Exists(partial))File.Delete(partial);
   }
  }

  internal bool ValidInstaller(string path){
   if(!File.Exists(path)||new FileInfo(path).Length!=size)return false;
   using(var file=File.OpenRead(path))
   using(var sha=SHA256.Create()){
    string actual=BitConverter.ToString(sha.ComputeHash(file)).Replace("-","");
    if(!actual.Equals(sha256,StringComparison.OrdinalIgnoreCase))return false;
   }
   var info=FileVersionInfo.GetVersionInfo(path);
   return Complete(Version)==new Version(info.FileMajorPart,info.FileMinorPart,info.FileBuildPart,info.FilePrivatePart);
  }

  static HttpWebResponse Get(Uri url,bool asset){
   ServicePointManager.SecurityProtocol|=SecurityProtocolType.Tls12;
   for(int redirects=0;redirects<5;redirects++){
    var request=(HttpWebRequest)WebRequest.Create(url);
    request.UserAgent=Brand.Name+"/"+Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
    if(!asset)request.Accept="application/vnd.github+json";
    request.AllowAutoRedirect=false;
    request.Timeout=15000;
    request.ReadWriteTimeout=30000;
    var response=(HttpWebResponse)request.GetResponse();
    if(response.StatusCode==HttpStatusCode.OK)return response;
    using(response){
     int status=(int)response.StatusCode;
     Uri next;
     if(!asset||status<300||status>=400||!Uri.TryCreate(url,response.Headers["Location"],out next)||!IsAssetHost(next))break;
     url=next;
    }
   }
   throw new IOException("GitHub вернул неожиданный адрес загрузки.");
  }

  static bool IsAssetHost(Uri url){
   return url.Scheme==Uri.UriSchemeHttps&&url.IsDefaultPort&&url.UserInfo.Length==0&&
    (url.Host=="release-assets.githubusercontent.com"||url.Host=="objects.githubusercontent.com"||url.Host=="github-releases.githubusercontent.com");
  }
 }

 public sealed partial class Overlay {
  static readonly TimeSpan UpdateCheckInterval=TimeSpan.FromHours(6);
  readonly DispatcherTimer updateTimer=new DispatcherTimer{Interval=TimeSpan.FromMinutes(1)};
  DateTime nextUpdateCheck,nextUpdateAttempt;
  bool autoUpdate,updateBusy,updateInstalling;
  VantaRelease availableUpdate;

  void BindUpdates(){
   var toggle=C<ToggleButton>("AutoUpdateSwitch");
   toggle.IsChecked=autoUpdate;
   toggle.Click+=(s,e)=>{
    autoUpdate=toggle.IsChecked==true;
    SavePrefs();
    if(autoUpdate){nextUpdateCheck=DateTime.MinValue;nextUpdateAttempt=DateTime.MinValue;StartUpdateChecks();}
    else updateTimer.Stop();
   };
   C<Button>("UpdateButton").Click+=async (s,e)=>{
    if(availableUpdate==null)await CheckUpdates();
    else await InstallUpdate(false);
   };
   updateTimer.Tick+=(s,e)=>RunAutomaticUpdate();
   C<TextBlock>("UpdateVersion").Text="Версия "+Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
  }

  void StartUpdateChecks(){
   if(!autoUpdate||preview||updateTimer.IsEnabled)return;
   updateTimer.Start();
   Ui(RunAutomaticUpdate);
  }

  async void RunAutomaticUpdate(){
   if(!autoUpdate||updateBusy||updateInstalling||exitStarting)return;
   if(DateTime.UtcNow>=nextUpdateCheck)await CheckUpdates();
   if(autoUpdate&&availableUpdate!=null&&DateTime.UtcNow>=nextUpdateAttempt)await InstallUpdate(true);
  }

  async Task CheckUpdates(){
   if(updateBusy||updateInstalling||exitStarting)return;
   updateBusy=true;
   SetUpdateStatus("Проверяю обновления…");
   try{
    var installed=Assembly.GetExecutingAssembly().GetName().Version;
    availableUpdate=await Task.Run(()=>VantaRelease.Check(installed));
    nextUpdateCheck=DateTime.UtcNow+UpdateCheckInterval;
    SetUpdateStatus(availableUpdate==null?"Установлена последняя версия.":"Доступна Vanta "+availableUpdate.Version);
   }catch(Exception ex){
    nextUpdateCheck=DateTime.UtcNow.AddMinutes(30);
    Log.Write("Проверка обновлений: "+ex.Message);
    SetUpdateStatus("Не удалось проверить обновления. "+ex.Message);
   }finally{updateBusy=false;UpdateButton();}
  }

  async Task InstallUpdate(bool automatic){
   var release=availableUpdate;
   if(release==null||updateBusy||updateInstalling||exitStarting)return;
   updateBusy=true;
   UpdateButton();
   try{
    if(!await CanInstallUpdate(automatic))return;
    SetUpdateStatus("Скачиваю и проверяю Vanta "+release.Version+"…");
    string folder=Path.Combine(Path.GetTempPath(),Brand.Name+"-update");
    string installer=await Task.Run(()=>release.Download(folder));
    if(exitStarting||(automatic&&!autoUpdate)){
     SetUpdateStatus("Доступна Vanta "+release.Version);
     return;
    }
    if(!await CanInstallUpdate(automatic)||exitStarting||(automatic&&!autoUpdate))return;
    updateInstalling=true;
    UpdateControls();
    SetUpdateStatus("Устанавливаю Vanta "+release.Version+"…");
    Log.Write("Запущена установка Vanta "+release.Version);
    string arguments=automatic?"--silent --background-update":"--silent";
    using(var process=Process.Start(new ProcessStartInfo(installer,arguments){WorkingDirectory=folder,UseShellExecute=false,CreateNoWindow=true})){
     int code=await Task.Run(()=>{process.WaitForExit();return process.ExitCode;});
     if(!exitStarting)throw new IOException(code==0?"Установщик завершился, но Vanta не перезапустилась.":"Установщик завершился с кодом "+code+".");
    }
   }catch(Exception ex){
    nextUpdateAttempt=DateTime.UtcNow.AddMinutes(30);
    Log.Write("Обновление Vanta: "+ex.Message);
    SetUpdateStatus("Не удалось обновить Vanta. "+ex.Message);
   }finally{
    updateBusy=false;updateInstalling=false;
    if(!exitStarting){UpdateControls();UpdateButton();}
   }
  }

  async Task<bool> CanInstallUpdate(bool automatic){
   string installed=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs",Brand.InstallFolder,Brand.Exe);
   if(!string.Equals(Assembly.GetExecutingAssembly().Location,installed,StringComparison.OrdinalIgnoreCase)){
    SetUpdateStatus("Для обновления из меню запустите установленную Vanta.");
    return false;
   }
   bool outputsBusy=engine.Connected?await engine.OutputsBusy():engine.IsRunning;
   if(automatic&&gamesWatch.Current!=null){
    SetUpdateStatus("Vanta обновится после выхода из игры.");
    return false;
   }
   if(outputsBusy||busy||trimBusy||dialogOpen||engineRestarting||record||recordTransition){
    SetUpdateStatus(automatic?"Vanta обновится после завершения записи или текущей операции.":"Завершите запись или текущую операцию и нажмите «Обновить» снова.");
    return false;
   }
   return true;
  }

  void SetUpdateStatus(string text){
   if(!exitStarting)C<TextBlock>("UpdateStatus").Text=text;
   UpdateButton();
  }

  void UpdateButton(){
   if(exitStarting)return;
   var button=C<Button>("UpdateButton");
   button.Content=availableUpdate==null?"Проверить обновления":"Обновить";
   button.IsEnabled=!updateBusy&&!updateInstalling;
   var notes=C<TextBox>("UpdateNotes");
   notes.Visibility=availableUpdate==null?Visibility.Collapsed:Visibility.Visible;
   if(availableUpdate!=null&&notes.Text!=availableUpdate.Notes)notes.Text=availableUpdate.Notes;
  }
 }
}
