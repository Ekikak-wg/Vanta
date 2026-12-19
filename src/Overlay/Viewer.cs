using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WF=System.Windows.Forms;

namespace ReplayOverlay {
 // Читаем кадры напрямую из FFmpeg, в том числе в Windows без Media Player.
 public sealed class VideoPreview {
  readonly Image image;
  readonly int width,height;
  Process decoder,audio;
  string file,ffmpeg;
  bool running,muted;
  double volume=0.8,seconds,length;
  int generation;
  public event Action MediaEnded;
  public event Action<string> Status;
  public VideoPreview(Image image,int width,int height){this.image=image;this.width=width;this.height=height;}
  public bool HasVideo{get{return image.Source!=null;}}
  public bool IsMuted{get{return muted;}set{muted=value;RefreshAudio();}}
  public double Volume{get{return volume;}set{volume=value;RefreshAudio();}}
  public bool Loaded{get{return file!=null;}}
  public TimeSpan Position{
   get{return TimeSpan.FromSeconds(seconds);}
   set{seconds=Math.Max(0,value.TotalSeconds);if(length>0)seconds=Math.Min(seconds,length);if(Loaded)Decode();}
  }
  public void Open(string path,string exe,double duration,double start,bool play){
   Close();file=path;ffmpeg=exe;length=duration;seconds=start;running=play;Decode();
  }
  public void Play(){if(Loaded&&!running){running=true;Decode();}}
  public void Pause(){if(running){running=false;StopProcesses();}}
  public void Close(){StopProcesses();file=null;running=false;seconds=0;image.Source=null;}
  static void Stop(ref Process process){
   var p=process;process=null;
   if(p==null)return;
   try{if(!p.HasExited)p.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}
   p.Dispose();
  }
  void StopProcesses(){generation++;Stop(ref audio);Stop(ref decoder);}
  void RefreshAudio(){
   Stop(ref audio);
   if(!running||muted||volume<=0||decoder==null)return;
   string exe=Path.Combine(Path.GetDirectoryName(ffmpeg),"ffplay.exe");
   if(!File.Exists(exe))return;
   string args="-nodisp -autoexit -vn -loglevel quiet -volume "+(int)(volume*100)+" -ss "+Format(seconds)+" -i \""+file+"\"";
   try{audio=Process.Start(new ProcessStartInfo(exe,args){UseShellExecute=false,CreateNoWindow=true});}
   catch(System.ComponentModel.Win32Exception ex){if(Status!=null)Status(ex.Message);}
  }
  static string Format(double value){return value.ToString("0.######",System.Globalization.CultureInfo.InvariantCulture);}
  async void Decode(){
   StopProcesses();
   int token=generation;
   bool play=running;
   double start=length>0?Math.Min(seconds,Math.Max(0,length-0.05)):seconds;
   try{
    await System.Threading.Tasks.Task.Delay(play?1:65);
    if(token!=generation)return;
    string filter="fps=30,scale="+width+":"+height+":force_original_aspect_ratio=decrease,pad="+width+":"+height+":(ow-iw)/2:(oh-ih)/2";
    string args="-nostdin -v error -ss "+Format(start)+" -i \""+file+"\" -map 0:v:0 -an -vf "+filter+
     (play?"":" -frames:v 1")+" -pix_fmt bgra -f rawvideo pipe:1";
    decoder=Process.Start(new ProcessStartInfo(ffmpeg,args){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true});
    var stream=decoder.StandardOutput.BaseStream;
    var buffer=new byte[width*height*4];
    var bitmap=new WriteableBitmap(width,height,96,96,PixelFormats.Bgra32,null);
    var clock=new Stopwatch();
    int frames=0;
    while(token==generation){
     bool complete=await System.Threading.Tasks.Task.Run(()=>ReadFrame(stream,buffer));
     if(token!=generation)return;
     if(!complete){
      if(frames==0)throw new IOException("Не удалось прочитать видеокадр.");
      break;
     }
     if(frames==0){
      image.Source=bitmap;
      if(Status!=null)Status("");
      if(play)RefreshAudio();
      clock.Start();
     }
     int delay=(int)(frames*1000L/30-clock.ElapsedMilliseconds);
     if(delay>0)await System.Threading.Tasks.Task.Delay(delay);
     if(token!=generation)return;
     bitmap.WritePixels(new Int32Rect(0,0,width,height),buffer,width*4,0);
     if(play)seconds=start+frames/30.0;
     frames++;
     if(!play)break;
    }
    if(play&&length>0)seconds=length;
   }catch(Exception ex){
    if(token==generation&&Status!=null)Status("Предпросмотр недоступен. "+ex.Message);
   }finally{
    if(token==generation){
     StopProcesses();running=false;
     if(play&&MediaEnded!=null)MediaEnded();
    }
   }
  }
  static bool ReadFrame(Stream stream,byte[] buffer){
   int offset=0;
   while(offset<buffer.Length){
    int n=stream.Read(buffer,offset,buffer.Length-offset);
    if(n==0)return false;
    offset+=n;
   }
   return true;
  }
 }

 // Просмотр клипа или скриншота во весь экран: видео — пуск, пауза, перемотка, громкость;
 // картинка — масштаб колесом и кнопками, перетаскивание мышью. Окно не попадает в запись. Esc — закрыть.
 public sealed class MediaViewer {
  [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h,uint affinity);
  readonly Window w;VideoPreview player;Slider seek;TextBlock time;Button play;DispatcherTimer timer;bool playing,syncing;
  Image image;ScaleTransform scale;TranslateTransform pan;Point dragFrom;bool dragging;
  public event Action<double,double> Closed; // позиция видео (с), громкость 0…1 — чтобы вернуть их в маленький проигрыватель

  static Brush B(string c){return OverlayWindows.B(c);}
  static Button Btn(string glyph,string tip){return new Button{Content=new TextBlock{Text=glyph,FontFamily=OverlayWindows.Icons,FontSize=15,Foreground=B("#F5F6F7")},Width=40,Height=36,Padding=new Thickness(0),Background=B("#33FFFFFF"),ToolTip=tip,Margin=new Thickness(0,0,6,0)};}

  public MediaViewer(Window owner,string path,bool isImage,double position,double volume,bool muted,bool capturable,string ffmpeg=null){
   w=new Window{Title="Replay — просмотр",WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize,Background=B("#F0000000"),Topmost=true,ShowInTaskbar=false,Owner=owner,FontFamily=new FontFamily("Segoe UI"),Foreground=B("#F5F6F7"),UseLayoutRounding=true};
   var area=WF.Screen.FromHandle(new WindowInteropHelper(owner).Handle).Bounds;
   w.SourceInitialized+=(s,e)=>{var src=PresentationSource.FromVisual(w);double sx=1,sy=1;if(src!=null){sx=src.CompositionTarget.TransformFromDevice.M11;sy=src.CompositionTarget.TransformFromDevice.M22;}
    w.Left=area.Left*sx;w.Top=area.Top*sy;w.Width=area.Width*sx;w.Height=area.Height*sy;if(!capturable)SetWindowDisplayAffinity(new WindowInteropHelper(w).Handle,0x11);};
   var root=new Grid();root.RowDefinitions.Add(new RowDefinition());root.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
   var bar=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(20,10,20,20),HorizontalAlignment=HorizontalAlignment.Center};Grid.SetRow(bar,1);
   var title=new TextBlock{Text=System.IO.Path.GetFileName(path),FontSize=14,Foreground=B("#C4CAD2"),Margin=new Thickness(20,16,0,0),HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top};
   var close=Btn("","Закрыть (Esc)");close.HorizontalAlignment=HorizontalAlignment.Right;close.VerticalAlignment=VerticalAlignment.Top;close.Margin=new Thickness(0,12,16,0);close.Click+=(s,e)=>w.Close();
   Style sliderStyle=owner.TryFindResource(typeof(Slider)) as Style; // те же ползунки, что в меню
   if(!isImage){
    var display=new Image{Stretch=Stretch.Uniform};root.Children.Add(display);
    player=new VideoPreview(display,1280,720){Volume=volume,IsMuted=muted};
    play=Btn("","Пауза (пробел)");play.Click+=(s,e)=>Toggle();bar.Children.Add(play);
    seek=new Slider{Width=Math.Max(300,area.Width*0.45),VerticalAlignment=VerticalAlignment.Center,IsMoveToPointEnabled=true,Margin=new Thickness(4,0,12,0)};seek.ValueChanged+=(s,e)=>{if(!syncing)player.Position=TimeSpan.FromSeconds(e.NewValue);UpdateTime();};if(sliderStyle!=null)seek.Style=sliderStyle;bar.Children.Add(seek);
    time=new TextBlock{FontSize=13,Foreground=B("#C4CAD2"),VerticalAlignment=VerticalAlignment.Center,Width=120};bar.Children.Add(time);
    var mute=Btn(muted?"":"","Звук вкл / выкл");mute.Click+=(s,e)=>{player.IsMuted=!player.IsMuted;((TextBlock)mute.Content).Text=player.IsMuted?"":"";};bar.Children.Add(mute);
    var vol=new Slider{Width=110,Minimum=0,Maximum=1,Value=volume,VerticalAlignment=VerticalAlignment.Center,ToolTip="Громкость"};vol.ValueChanged+=(s,e)=>{player.Volume=e.NewValue;if(player.IsMuted&&e.NewValue>0){player.IsMuted=false;((TextBlock)mute.Content).Text="";}};if(sliderStyle!=null)vol.Style=sliderStyle;bar.Children.Add(vol);
    player.MediaEnded+=()=>{playing=false;player.Pause();((TextBlock)play.Content).Text="";};
    timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(200)};timer.Tick+=(s,e)=>{syncing=true;seek.Value=player.Position.TotalSeconds;syncing=false;UpdateTime();};
    var message=new TextBlock{Foreground=B("#FFFFFF"),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
    root.Children.Add(message);
    player.Status+=text=>message.Text=text;
    w.Loaded+=async (sender,args)=>{
     double duration=await System.Threading.Tasks.Task.Run(()=>Ffmpeg.Duration(Ffmpeg.Probe(ffmpeg),path));
     if(!w.IsVisible)return;
     seek.Maximum=Math.Max(1,duration);
     player.Open(path,ffmpeg,duration,position,true);playing=true;timer.Start();UpdateTime();
    };}
   else{
    var bi=new BitmapImage();bi.BeginInit();bi.CacheOption=BitmapCacheOption.OnLoad;bi.UriSource=new Uri(path);bi.EndInit();bi.Freeze();
    scale=new ScaleTransform(1,1);pan=new TranslateTransform();var tg=new TransformGroup();tg.Children.Add(scale);tg.Children.Add(pan);
    image=new Image{Source=bi,Stretch=Stretch.Uniform,RenderTransform=tg,RenderTransformOrigin=new Point(0.5,0.5),Cursor=Cursors.SizeAll};
    var host=new Border{Background=Brushes.Transparent,ClipToBounds=true,Child=image};root.Children.Add(host);
    host.MouseWheel+=(s,e)=>Zoom(e.Delta>0?1.2:1/1.2);
    host.MouseLeftButtonDown+=(s,e)=>{dragging=true;dragFrom=e.GetPosition(host);host.CaptureMouse();};
    host.MouseMove+=(s,e)=>{if(!dragging)return;var p=e.GetPosition(host);pan.X+=p.X-dragFrom.X;pan.Y+=p.Y-dragFrom.Y;dragFrom=p;};
    host.MouseLeftButtonUp+=(s,e)=>{dragging=false;host.ReleaseMouseCapture();};
    var minus=Btn("","Уменьшить");minus.Click+=(s,e)=>Zoom(1/1.25);bar.Children.Add(minus);
    var plus=Btn("","Увеличить");plus.Click+=(s,e)=>Zoom(1.25);bar.Children.Add(plus);
    var fit=Btn("","Вписать в экран");fit.Click+=(s,e)=>{scale.ScaleX=scale.ScaleY=1;pan.X=pan.Y=0;};bar.Children.Add(fit);
    bar.Children.Add(new TextBlock{Text=bi.PixelWidth+" × "+bi.PixelHeight,FontSize=13,Foreground=B("#C4CAD2"),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(8,0,16,0)});}
   var original=new Button{Content="Открыть файл",Padding=new Thickness(14,8,14,8),Background=B("#33FFFFFF"),Foreground=B("#F5F6F7"),ToolTip="В программе по умолчанию"};
   original.Click+=(s,e)=>{try{Process.Start(new ProcessStartInfo(path){UseShellExecute=true});w.Close();}catch(Exception){}};bar.Children.Add(original);
   root.Children.Add(bar);root.Children.Add(title);root.Children.Add(close);w.Content=root;
   w.KeyDown+=(s,e)=>{if(e.Key==Key.Escape){w.Close();e.Handled=true;}else if(e.Key==Key.Space&&player!=null){Toggle();e.Handled=true;}
    else if(player!=null&&(e.Key==Key.Left||e.Key==Key.Right)){player.Position+=TimeSpan.FromSeconds(e.Key==Key.Left?-5:5);e.Handled=true;}};
   w.Closed+=(s,e)=>{double pos=0,vol=volume;if(player!=null){pos=player.Position.TotalSeconds;vol=player.Volume;if(timer!=null)timer.Stop();player.Close();}if(Closed!=null)Closed(pos,vol);};
  }
  void Toggle(){if(playing){player.Pause();playing=false;((TextBlock)play.Content).Text="";}else{if(seek.Maximum>0&&player.Position.TotalSeconds>=seek.Maximum-0.05)player.Position=TimeSpan.Zero;player.Play();playing=true;((TextBlock)play.Content).Text="";}}
  void UpdateTime(){if(time==null)return;time.Text=ClipLibrary.Time(player.Position.TotalSeconds,true)+" / "+ClipLibrary.Time(seek.Maximum);}
  void Zoom(double k){double s=Math.Max(0.2,Math.Min(16,scale.ScaleX*k));scale.ScaleX=scale.ScaleY=s;}
  public void Show(){w.Show();w.Activate();}
 }
}
