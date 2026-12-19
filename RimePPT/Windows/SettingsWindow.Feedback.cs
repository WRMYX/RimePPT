using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using RimePPT.Core;
using RimePPT.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.Devices.Input;
using Windows.UI.ViewManagement;
using System.Runtime.InteropServices;

namespace RimePPT.Windows;

public sealed partial class SettingsWindow
{
    const string IssueRoot="https://github.com/WRMYX/RimePPT/issues";
    readonly CancellationTokenSource feedbackLifetime=new();
    static string DiagnosticsFolder=>Path.Combine(Path.GetDirectoryName(AppLog.Root)!,"Diagnostics");

    static string FormatFileSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024d:0.#} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024d * 1024):0.#} MB",
        _ => $"{bytes / (1024d * 1024 * 1024):0.#} GB"
    };

    static TextBlock Note(string text,double size=14)=>new(){Text=text,TextWrapping=TextWrapping.Wrap,FontSize=size};
    static Button ActionButton(string label,Action action)
    {
        var b=new Button{Content=label,MinHeight=40};
        b.Click+=(_,_)=>action();
        return b;
    }
    static Button IconButton(string glyph,string label,Action action,bool accent=false)
    {
        var content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8,VerticalAlignment=VerticalAlignment.Center};
        content.Children.Add(new FontIcon{Glyph=glyph,FontSize=14,VerticalAlignment=VerticalAlignment.Center});
        content.Children.Add(new TextBlock{Text=label,VerticalAlignment=VerticalAlignment.Center});
        var b=new Button{Content=content,MinHeight=38,Padding=new Thickness(14,6,14,6)};
        if(accent) b.Style=(Style)Application.Current.Resources["AccentButtonStyle"];
        b.Click+=(_,_)=>action();
        return b;
    }
    static void PlayFeedbackTransition(UIElement target,float offsetX,float offsetY,int durationMs=180)
    {
        if(!new UISettings().AnimationsEnabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(target,true);
        var visual=ElementCompositionPreview.GetElementVisual(target);
        var compositor=visual.Compositor;
        var ease=compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f,0.80f),new Vector2(0.20f,1.00f));

        var fade=compositor.CreateScalarKeyFrameAnimation();
        fade.Duration=TimeSpan.FromMilliseconds(Math.Min(160,durationMs));
        fade.InsertKeyFrame(0f,0f);
        fade.InsertKeyFrame(1f,1f,ease);
        visual.StartAnimation("Opacity",fade);

        if(Math.Abs(offsetX)>0.1f||Math.Abs(offsetY)>0.1f)
        {
            var slide=compositor.CreateVector3KeyFrameAnimation();
            slide.Duration=TimeSpan.FromMilliseconds(durationMs);
            slide.InsertKeyFrame(0f,new Vector3(offsetX,offsetY,0f));
            slide.InsertKeyFrame(1f,Vector3.Zero,ease);
            visual.StartAnimation("Translation",slide);
        }
    }
    static void AnimateChevron(FrameworkElement chevron,bool expanded)
    {
        var visual=ElementCompositionPreview.GetElementVisual(chevron);
        visual.CenterPoint=new Vector3(7f,7f,0f);
        float target=expanded?180f:0f;
        if(!new UISettings().AnimationsEnabled)
        {
            visual.StopAnimation("RotationAngleInDegrees");
            visual.RotationAngleInDegrees=target;
            return;
        }
        var compositor=visual.Compositor;
        var ease=compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f,0.80f),new Vector2(0.20f,1.00f));
        var rotate=compositor.CreateScalarKeyFrameAnimation();
        rotate.Duration=TimeSpan.FromMilliseconds(160);
        rotate.InsertExpressionKeyFrame(0f,"this.StartingValue");
        rotate.InsertKeyFrame(1f,target,ease);
        visual.StartAnimation("RotationAngleInDegrees",rotate);
    }
    static void CopyFeedback(string value)
    {
        var data=new DataPackage();
        data.SetText(value);
        Clipboard.SetContent(data);
    }
    static string EnvironmentSummary()
    {
        var area=Microsoft.UI.Windowing.DisplayArea.Primary.OuterBounds;
        string touch="未知";
        try { touch=new TouchCapabilities().TouchPresent==1?"支持":"未检测到"; } catch { }
        var host=App.PowerPoint.IsPresenting?"PowerPoint":App.Wps.IsPresenting?"WPS":App.Debug.IsPresenting?"模拟放映":WhiteboardWindow.IsOpen?"独立画板":"未检测到放映";
        return $"RimePPT {GitHubUpdateService.InstalledVersion} · {GitHubUpdateService.Channel}\nWindows {Environment.OSVersion.Version} · {RuntimeInformation.OSArchitecture}\n{host} · {App.EffectiveInkBackend}\n主屏 {area.Width} × {area.Height} · 触摸{touch}";
    }
    string DeviceDetails()=>EnvironmentSummary()+$" · 设置窗口缩放 {WindowRoot.XamlRoot.RasterizationScale:P0}";

    void FeedbackHome()=>ShowFeedbackHome(animate:false);

    void ShowFeedbackHome(bool animate)
    {
        var root=FeedbackBody.Children;
        root.Clear();
        FeedbackPage.ChangeView(null,0,null);
        var home=new StackPanel{Spacing=12};
        var children=home.Children;
        void Card(string glyph,string title,string description,Action onClick,
            TextBlock? detail=null,FontIcon? arrow=null)
        {
            var b=ActionButton("",onClick);
            b.HorizontalAlignment=HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            b.Padding=new Thickness(18,14,18,14);
            var grid=new Grid{ColumnSpacing=16};
            foreach(var width in new[]{GridLength.Auto,new GridLength(1,GridUnitType.Star),GridLength.Auto})
                grid.ColumnDefinitions.Add(new ColumnDefinition{Width=width});
            grid.Children.Add(new FontIcon{Glyph=glyph});
            var info=new StackPanel{Spacing=3};
            info.Children.Add(Note(title,17));
            detail??=Note(description);detail.Opacity=.78;info.Children.Add(detail);
            Grid.SetColumn(info,1);grid.Children.Add(info);
            arrow??=new FontIcon{Glyph="\uE76C",FontSize=14,Width=14,Height=14};
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b,title);
            Grid.SetColumn(arrow,2);grid.Children.Add(arrow);
            b.Content=grid; children.Add(b);
        }
        var message=Note("");
        Card("\uE939","提交反馈","报告问题、分享功能建议或反馈兼容性问题",()=>FeedbackForm("bug"));
        var githubGrid=new Grid{ColumnSpacing=16};
        githubGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        githubGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        githubGrid.Children.Add(new FontIcon{Glyph="\uE8A7",VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,4,0,0)});
        var githubInfo=new StackPanel{Spacing=4};
        githubInfo.Children.Add(Note("GitHub Issues",17));
        var githubDesc=Note("查看已有问题或通过 GitHub 提交");
        githubDesc.Opacity=.78;
        githubInfo.Children.Add(githubDesc);
        var githubLink=new HyperlinkButton
        {
            Content="GitHub · WRMYX/RimePPT/issues",
            NavigateUri=new Uri(IssueRoot),
            HorizontalAlignment=HorizontalAlignment.Left,
            Padding=new Thickness(0,4,0,4),
        };
        githubInfo.Children.Add(githubLink);
        Grid.SetColumn(githubInfo,1);
        githubGrid.Children.Add(githubInfo);
        children.Add(new Border
        {
            Style=(Style)PageHost.Resources["CardBorder"],
            Padding=new Thickness(18,14,18,14),
            Child=githubGrid,
        });
        var tools=new StackPanel{Spacing=10,Visibility=Visibility.Collapsed,Margin=new Thickness(18,0,18,0)};
        var summary=Note("展开查看日志容量和管理选项");
        var chevron=new FontIcon{Glyph="\uE70D",FontSize=14,Width=14,Height=14};
        Card("\uE8A5","日志与诊断","",async ()=>{
            bool expand=tools.Visibility==Visibility.Collapsed;
            tools.Visibility=expand?Visibility.Visible:Visibility.Collapsed;
            AnimateChevron(chevron,expand);
            if(expand) PlayFeedbackTransition(tools,0f,-8f,160);
            if(!expand) return;
            try{await Refresh(false);}catch{summary.Text="无法读取日志目录";}
        },summary,chevron);
        children.Add(tools);children.Add(message);
        root.Add(home);
        if(animate) PlayFeedbackTransition(home,-16f,0f,180);

        async Task Refresh(bool clear)
        {
            long bytes=await Task.Run(()=>AppLog.Clean(clear));
            summary.Text=$"已使用 {FormatFileSize(bytes)} · 保留最近 30 天";
        }
        void Tool(string label,Func<Task> run)
        {
            tools.Children.Add(ActionButton(label,async ()=>{
                try{await run();}catch{message.Text="操作未完成，请检查目录权限或重试。";}
            }));
        }
        Tool("打开日志文件夹",async ()=>{
            Directory.CreateDirectory(AppLog.Root);
            await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(AppLog.Root));
        });
        Tool("复制运行环境",()=>{CopyFeedback(DeviceDetails());message.Text="已复制运行环境。";return Task.CompletedTask;});
        Tool("导出脱敏日志 ZIP",async ()=>{
            var path=await Task.Run(()=>AppLog.Export(DiagnosticsFolder));
            message.Text="已导出最近的日志片段，请分享前检查内容。\n"+path;
            await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(DiagnosticsFolder));
        });
        Tool("清理历史日志",async ()=>{
            var confirm=new ContentDialog{XamlRoot=WindowRoot.XamlRoot,Title="清理历史日志？",Content="仅清除今天以前的运行日志，保留已导出的诊断包。",PrimaryButtonText="清理",CloseButtonText="取消"};
            if(await confirm.ShowAsync()==ContentDialogResult.Primary) await Refresh(true);
        });
    }
    static async void OpenIssue(string url,TextBlock message)
    {
        try { if(await Launcher.LaunchUriAsync(new Uri(url)))return; }catch{}
        message.Visibility=Visibility.Visible;
        message.Text="请在浏览器打开 "+url;
    }
    void FeedbackForm(string initialKind="bug")
    {
        var root=FeedbackBody.Children;
        root.Clear();
        FeedbackPage.ChangeView(null,0,null);
        string kind=initialKind is "enhancement" or "compatibility" ? initialKind : "bug";
        var panel=new StackPanel{Spacing=12};
        var holder=new ContentControl{Content=panel,HorizontalContentAlignment=HorizontalAlignment.Stretch};
        root.Add(holder);
        var cache=Path.Combine(Path.GetTempPath(),"RimePPT","Feedback",Guid.NewGuid().ToString("N"));
        var owned=new List<string>();
        void Cleanup()
        {
            foreach(var file in owned) try { File.Delete(file); } catch(IOException) { } catch(UnauthorizedAccessException) { }
            try { Directory.Delete(cache,false); } catch(IOException) { } catch(UnauthorizedAccessException) { }
        }
        var cleanup=feedbackLifetime.Token.Register(Cleanup);
        void Discard(){ cleanup.Dispose(); Cleanup(); }
        var form=panel.Children;
        var backButton=IconButton("\uE72B","返回意见反馈",()=>{ Discard(); ShowFeedbackHome(animate:true); });
        form.Add(backButton);
        var heading=Note("提交反馈",21);
        heading.FontWeight=FontWeights.SemiBold;
        form.Add(heading);

        // 表单内选择具体反馈类型：切换时联动字段标题，不清空已填写内容
        form.Add(Note("选择问题类型",14));
        var kindGrid=new Grid{ColumnSpacing=8};
        kindGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        kindGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        kindGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        var kindChoices=new (string Key,string Glyph,string Title,string Desc)[]
        {
            ("bug","\uE7BA","报告问题","异常、崩溃或功能失效"),
            ("enhancement","\uE8D4","功能建议","使用场景与改进想法"),
            ("compatibility","\uE7F8","兼容性问题","PPT、WPS 或触摸适配"),
        };
        var kindButtons=new List<(string Key,ToggleButton Button)>();

        TextBox Field(string title,int lines,int max)
        {
            var t=new TextBox{Header=title,AcceptsReturn=lines>1,TextWrapping=TextWrapping.Wrap,MinHeight=lines*25+36,MaxLength=max};
            form.Add(t);
            return t;
        }
        form.Add(kindGrid);
        var title=Field("标题",1,100);
        var description=Field("问题描述",3,2600);
        var steps=Field("复现步骤",3,2400);
        var expected=Field("预期结果",2,1400);
        var env=new CheckBox{Content="附带运行环境信息",IsChecked=true};
        var logs=new CheckBox{Content="附带脱敏诊断 ZIP（仅维护者可见）"};
        var files=new List<FeedbackFile>();
        var list=new StackPanel{Spacing=6};
        var counter=Note("");
        var status=Note("");
        var drop=new Button{Content="＋  添加图片、视频或文本日志，也可拖放文件",AllowDrop=true,HorizontalAlignment=HorizontalAlignment.Stretch,MinHeight=76};
        var paste=new Button{Content="粘贴截图",MinHeight=40};
        form.Add(Note("附件（可选）",17));form.Add(Note("附件默认仅维护者可见，存放在 Backblaze B2，保留 30 天。公开图片会显示在 GitHub，公开视频可通过链接播放。公开内容可能被缓存。"));form.Add(drop);form.Add(paste);form.Add(list);form.Add(counter);
        form.Add(env);form.Add(logs);
        var preview=Note("");
        preview.IsTextSelectionEnabled=true;
        preview.HorizontalAlignment=HorizontalAlignment.Stretch;
        var review=new Expander
        {
            Header="预览公开内容",
            Content=preview,
            HorizontalAlignment=HorizontalAlignment.Stretch,
            HorizontalContentAlignment=HorizontalAlignment.Stretch,
        };
        form.Add(review);
        var consent=new CheckBox{Content=Note("我已检查隐私信息，同意将正文及标为公开的附件发布到 GitHub。")};
        form.Add(consent);
        string Summary()=>string.Join("\n\n",new[]{description,steps,expected}.Select(t=>t.Header+"\n"+t.Text.Trim()))+
            (env.IsChecked==true?"\n\n运行环境\n"+DeviceDetails():"");
        void UpdatePreview()
        {
            var sections=new List<string>();
            if(!string.IsNullOrWhiteSpace(title.Text)) sections.Add(title.Text.Trim());
            var summary=Summary().Trim();
            if(!string.IsNullOrWhiteSpace(summary)) sections.Add(summary);
            if(files.Count>0) sections.Add(string.Join("\n",files.Select((f,i)=>$"附件 {i+1} · {f.Ext} · {(f.Visible?"公开":"仅维护者")}")));
            preview.Text=string.Join("\n\n",sections);
        }
        void Changed(){consent.IsChecked=false;UpdatePreview();}
        void ApplyKind(string selected,bool notify)
        {
            kind=selected;
            foreach(var item in kindButtons) item.Button.IsChecked=item.Key==kind;
            bool idea=kind=="enhancement";
            description.Header=idea?"使用场景和当前不便":"问题描述";
            steps.Header=idea?"希望增加的功能":"复现步骤";
            expected.Header=idea?"期望的交互方式":"预期结果";
            if(notify) Changed();
        }
        for(int i=0;i<kindChoices.Length;i++)
        {
            var choice=kindChoices[i];
            var inner=new StackPanel{Spacing=3};
            var top=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
            top.Children.Add(new FontIcon{Glyph=choice.Glyph,FontSize=15,VerticalAlignment=VerticalAlignment.Center});
            var label=new TextBlock{Text=choice.Title,FontSize=14,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center};
            top.Children.Add(label);
            inner.Children.Add(top);
            var desc=new TextBlock{Text=choice.Desc,FontSize=12,Opacity=.78,TextWrapping=TextWrapping.Wrap};
            inner.Children.Add(desc);
            var btn=new ToggleButton
            {
                Content=inner,
                HorizontalAlignment=HorizontalAlignment.Stretch,
                HorizontalContentAlignment=HorizontalAlignment.Left,
                VerticalContentAlignment=VerticalAlignment.Center,
                Padding=new Thickness(12,10,12,10),
                MinHeight=58,
                IsChecked=choice.Key==kind,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn,choice.Title);
            btn.Click+=(_,_)=>ApplyKind(choice.Key,notify:true);
            Grid.SetColumn(btn,i);
            kindGrid.Children.Add(btn);
            kindButtons.Add((choice.Key,btn));
        }
        ApplyKind(kind,notify:false);

        foreach(var field in new[]{title,description,steps,expected}) field.TextChanged+=(_,_)=>Changed();
        env.Click+=(_,_)=>Changed();
        review.Expanding+=(_,_)=>UpdatePreview();
        void Render()
        {
            Changed();
            counter.Text=$"{files.Count} / 5 个附件 · {FormatFileSize(files.Sum(x=>x.Size))} / 40 MB";
            list.Children.Clear();
            foreach(var f in files)
            {
                var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
                if(f.Ext is "png" or "jpg" or "jpeg" or "webp" or "gif")
                    row.Children.Add(new Image{Width=48,Height=48,Source=new BitmapImage{DecodePixelWidth=80,UriSource=new Uri(f.Path)}});
                row.Children.Add(new TextBlock{Text=Path.GetFileName(f.Path),MaxWidth=170,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center});
                row.Children.Add(Note(FormatFileSize(f.Size)));
                if(f.Media)
                {
                    var visible=new CheckBox{Content="公开",IsChecked=f.Visible,MinWidth=70};
                    visible.Click+=(_,_)=>{files[files.IndexOf(f)]=f with{Visible=visible.IsChecked==true};Render();};
                    row.Children.Add(visible);
                }
                row.Children.Add(ActionButton("移除",()=>{files.Remove(f);if(f.Diagnostic)logs.IsChecked=false;Render();}));
                list.Children.Add(row);
            }
        }
        bool Add(string path,bool diagnostic=false)
        {
            var f=new FeedbackFile(path,diagnostic);
            if(!f.Fits(files)){status.Text="文件类型或大小不符合限制。图片 5 MB，GIF 8 MB，视频 30 MB，文本 2 MB，诊断包 5 MB。";return false;}
            files.Add(f); Render();return true;
        }
        drop.Click+=async (_,_)=>{
            try {
                var picker=new FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
                foreach(var ext in ".png .jpg .jpeg .gif .webp .mp4 .webm .txt .log".Split(' ')) picker.FileTypeFilter.Add(ext);
                foreach(var f in await picker.PickMultipleFilesAsync()) Add(f.Path);
            }catch{status.Text="无法读取所选文件。";}
        };
        drop.DragOver+=(_,e)=>{if(e.DataView.Contains(StandardDataFormats.StorageItems))e.AcceptedOperation=DataPackageOperation.Copy;};
        drop.Drop+=async (_,e)=>{
            var deferral=e.GetDeferral();
            try{foreach(var f in (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>())Add(f.Path);}
            catch{status.Text="无法读取拖入的文件。";}finally{deferral.Complete();}
        };
        paste.Click+=async (_,_)=>{
            try{
                using var input=await (await Clipboard.GetContent().GetBitmapAsync()).OpenReadAsync();
                var decoder=await global::Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(input);
                if((long)decoder.PixelWidth*decoder.PixelHeight>24000000)throw new IOException();
                using var pixels=await decoder.GetSoftwareBitmapAsync();
                Directory.CreateDirectory(cache);
                var path=Path.Combine(cache,Guid.NewGuid().ToString("N")+".png");
                owned.Add(path);
                using(var stream=File.Create(path)){
                    var encoder=await global::Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(global::Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,stream.AsRandomAccessStream());
                    encoder.SetSoftwareBitmap(pixels);await encoder.FlushAsync();
                }
                Add(path);
            }catch{status.Text="无法粘贴，请先复制一张截图。";}
        };
        logs.Click+=async (_,_)=>{
            files.RemoveAll(f=>f.Diagnostic);
            logs.IsEnabled=false;
            try{
                if(logs.IsChecked==true)
                {
                    var path=await Task.Run(()=>AppLog.Export(cache));
                    owned.Add(path);
                    if(_closed){Cleanup();return;}
                    logs.IsChecked=Add(path,true);
                }
            }
            catch{logs.IsChecked=false;status.Text="无法生成诊断包。";}
            finally{logs.IsEnabled=true;Render();}
        };
        Render();

        var fallback=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        fallback.Children.Add(ActionButton("复制内容",()=>{try{CopyFeedback(title.Text+"\n"+Summary());status.Text="已复制。";}catch{status.Text="剪贴板不可用。";}}));
        fallback.Children.Add(ActionButton("导出到本地",async ()=>{
            try{
                var snapshot=files.ToArray();
                var text=title.Text+"\n"+Summary();
                var path=await Task.Run(()=>{
                    Directory.CreateDirectory(DiagnosticsFolder);
                    var target=Path.Combine(DiagnosticsFolder,"Feedback-"+Guid.NewGuid().ToString("N")+".zip");
                    using var zip=ZipFile.Open(target,ZipArchiveMode.Create);
                    using(var output=new StreamWriter(zip.CreateEntry("feedback.txt").Open()))output.Write(text);
                    for(int i=0;i<snapshot.Length;i++)zip.CreateEntryFromFile(snapshot[i].Path,$"{i+1}.{snapshot[i].Ext}",CompressionLevel.NoCompression);
                    return target;
                });
                status.Text="已导出，包含所选私人附件，请勿直接公开。\n"+path;
                await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(DiagnosticsFolder));
            }catch{status.Text="无法导出反馈包。";}
        }));
        fallback.Children.Add(ActionButton("GitHub 反馈 ↗",()=>OpenIssue(IssueRoot+"/new/choose",status)));
        form.Add(fallback);
        var progress=new ProgressBar{Visibility=Visibility.Collapsed};
        root.Add(progress);root.Add(status);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10};
        root.Add(buttons);
        var service=new FeedbackService();
        CancellationTokenSource? active=null;
        var cancel=ActionButton("取消传输",()=>active?.Cancel());
        cancel.Visibility=Visibility.Collapsed;
        var submit=new Button{Content="提交反馈",MinHeight=42,Style=(Style)Application.Current.Resources["AccentButtonStyle"]};
        buttons.Children.Add(submit);buttons.Children.Add(cancel);

        PlayFeedbackTransition(holder,20f,0f,200);

        submit.Click+=async (_,_)=>{
            if(active!=null)return;
            if(!service.Uncertain && (!logs.IsEnabled||consent.IsChecked!=true||new[]{title,description,steps,expected}.Any(t=>string.IsNullOrWhiteSpace(t.Text))))
            {status.Text="请填写所有字段，等待附件准备完成并确认公开内容。";return;}
            active=CancellationTokenSource.CreateLinkedTokenSource(feedbackLifetime.Token);
            holder.IsEnabled=submit.IsEnabled=false;
            cancel.Visibility=progress.Visibility=Visibility.Visible;
            progress.Value=0;progress.IsIndeterminate=files.Count==0||service.Uncertain;
            status.Text=service.Uncertain?"正在查询上次提交结果…":"正在连接反馈服务…";
            try {
                var reporter=new Progress<double>(v=>{
                    if(active==null)return;
                    progress.Value=v;
                    status.Text=v>=100?"正在创建 Issue…":$"正在上传附件 {v:F0}%";
                });
                int number=await service.Submit(kind,title.Text.Trim(),Summary(),files.ToArray(),reporter,active.Token);
                if(_closed)return;
                Discard();
                ShowFeedbackSuccess(number,status);
            } catch(Exception ex) {
                if(service.Uncertain){
                    status.Text="尚未确认创建结果。请先查询或查看 GitHub 已有问题，避免重复提交。";
                    submit.Content="查询提交结果";
                    foreach(var item in form.OfType<Control>())item.IsEnabled=false;
                    foreach(var item in kindButtons)item.Button.IsEnabled=false;
                    backButton.IsEnabled=true;
                }else{
                    service=new FeedbackService();
                    status.Text=ex switch{
                        OperationCanceledException=>"已取消或连接超时，已保留填写内容。",
                        System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }=>"请求频繁或附件额度已满，请稍后重试。",
                        System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.UnsupportedMediaType }=>"文件内容和格式不匹配，请替换或移除附件。",
                        System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.RequestEntityTooLarge }=>"附件超过大小限制，请压缩或移除附件。",
                        System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.Gone }=>"附件上传已过期，请重新提交。",
                        InvalidOperationException=>"附件服务未开启，请移除附件或导出到本地。",
                        _=>"提交未完成，请检查网络或选择 GitHub 手动反馈。"
                    };
                }
            } finally{
                active.Dispose();active=null;
                cancel.Visibility=progress.Visibility=Visibility.Collapsed;
                holder.IsEnabled=submit.IsEnabled=true;
            }
        };
    }

    void ShowFeedbackSuccess(int number,TextBlock status)
    {
        var root=FeedbackBody.Children;
        root.Clear();
        status.Text="";
        status.Visibility=Visibility.Collapsed;

        var content=new StackPanel{Spacing=18};

        // 顶部成功图标徽章 + 标题与 Issue 编号
        var header=new Grid{ColumnSpacing=16};
        header.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        header.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});

        var badge=new Border
        {
            Width=44,
            Height=44,
            CornerRadius=new CornerRadius(22),
            VerticalAlignment=VerticalAlignment.Center,
            Background=(Brush)Application.Current.Resources["SystemFillColorSuccessBackgroundBrush"],
            Child=new FontIcon
            {
                Glyph="\uE73E",
                FontSize=20,
                Foreground=(Brush)Application.Current.Resources["SystemFillColorSuccessBrush"],
                HorizontalAlignment=HorizontalAlignment.Center,
                VerticalAlignment=VerticalAlignment.Center,
            },
        };
        header.Children.Add(badge);

        var titleStack=new StackPanel{Spacing=4,VerticalAlignment=VerticalAlignment.Center};
        var titleBlock=new TextBlock
        {
            Text="反馈提交成功",
            FontSize=20,
            FontWeight=FontWeights.SemiBold,
            TextWrapping=TextWrapping.Wrap,
        };
        var subBlock=new TextBlock
        {
            Text=$"感谢你的反馈。GitHub Issue #{number}",
            FontSize=14,
            Foreground=(Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping=TextWrapping.Wrap,
        };
        titleStack.Children.Add(titleBlock);
        titleStack.Children.Add(subBlock);
        Grid.SetColumn(titleStack,1);
        header.Children.Add(titleStack);
        content.Children.Add(header);

        // 带图标的水平操作按钮行
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10};
        actions.Children.Add(IconButton("\uE8A7","查看反馈",()=>OpenIssue(IssueRoot+"/"+number,status),accent:true));
        actions.Children.Add(IconButton("\uE73E","完成",()=>ShowFeedbackHome(animate:true)));
        content.Children.Add(actions);

        // 底部带信息图标的补充提示
        var hintRow=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        hintRow.Children.Add(new FontIcon
        {
            Glyph="\uE946",
            FontSize=14,
            Foreground=(Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            VerticalAlignment=VerticalAlignment.Center,
        });
        hintRow.Children.Add(new TextBlock
        {
            Text="如需补充材料，可在 GitHub 上回复该问题。",
            FontSize=13,
            Foreground=(Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping=TextWrapping.Wrap,
            VerticalAlignment=VerticalAlignment.Center,
        });
        content.Children.Add(hintRow);
        content.Children.Add(status);

        var card=new Border
        {
            Style=(Style)PageHost.Resources["CardBorder"],
            Padding=new Thickness(24),
            Child=content,
        };
        root.Add(card);
        FeedbackPage.ChangeView(null,0,null);
        PlayFeedbackTransition(card,0f,14f,200);
    }
}
