using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using ReplayOverlay;

static class UpdatesTest {
 static int failures;
 static readonly Type Release=typeof(ObsEngine).Assembly.GetType("ReplayOverlay.VantaRelease",true);
 static readonly MethodInfo Parse=Release.GetMethod("Parse",BindingFlags.Static|BindingFlags.NonPublic);
 static readonly MethodInfo ValidInstaller=Release.GetMethod("ValidInstaller",BindingFlags.Instance|BindingFlags.NonPublic);

 static void Check(bool value,string label){
  if(!value)failures++;
  Console.WriteLine((value?"OK    ":"FAIL  ")+label);
 }

 static object Read(object release,Version version){
  return Parse.Invoke(null,new object[]{Json.Encode(release),version});
 }

 static bool Rejected(object release,Version version){
  try{Read(release,version);return false;}
  catch(TargetInvocationException ex){return ex.InnerException is InvalidDataException;}
 }

 static int Main(string[] args){
  Console.OutputEncoding=System.Text.Encoding.UTF8;
  string installer=Path.GetFullPath(args[0]);
  Version current=typeof(ObsEngine).Assembly.GetName().Version;
  Version older=new Version(0,0,0);
  string tag="v"+current.ToString(3);
  string url=Brand.Repo+"/releases/download/"+tag+"/"+Brand.Setup;
  string hash;
  using(var sha=SHA256.Create())
  using(var file=File.OpenRead(installer))hash=BitConverter.ToString(sha.ComputeHash(file)).Replace("-","");
  var asset=Json.D("name",Brand.Setup,"state","uploaded","browser_download_url",url,"size",new FileInfo(installer).Length,"digest","sha256:"+hash);
  var release=Json.D("tag_name",tag,"body","## Изменения\n- Исправлена запись экрана.","assets",new object[]{asset});

  Check(Read(release,current)==null,"равная версия не предлагается для обновления");
  Check(Read(release,new Version(current.Major+1,0,0))==null,"более старая версия не устанавливается");
  release["prerelease"]=true;
  Check(Read(release,older)==null,"предварительный релиз пропускается");
  release["prerelease"]=false;

  var candidate=Read(release,older);
  Check(candidate!=null&&((string)Release.GetProperty("Notes").GetValue(candidate,null)).Contains("Исправлена запись экрана"),"у новой версии есть описание релиза");
  Check((bool)ValidInstaller.Invoke(candidate,new object[]{installer}),"установщик соответствует размеру, версии и SHA-256");
  asset["digest"]="sha256:"+new string('0',64);
  Check(!(bool)ValidInstaller.Invoke(Read(release,older),new object[]{installer}),"установщик с неверной суммой отклонён");
  asset.Remove("digest");
  Check(Rejected(release,older),"релиз без контрольной суммы отклонён");
  asset["digest"]="sha256:"+hash;
  asset["browser_download_url"]="https://example.com/"+Brand.Setup;
  Check(Rejected(release,older),"ссылка на чужой источник отклонена");

  return failures==0?0:1;
 }
}
