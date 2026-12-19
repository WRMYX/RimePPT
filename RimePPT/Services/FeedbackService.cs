using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace RimePPT.Services;

internal sealed record FeedbackFile(string Path, bool Diagnostic=false, bool Visible=false)
{
    public string Ext => System.IO.Path.GetExtension(Path).TrimStart('.').ToLowerInvariant();
    public long Size { get; } = new FileInfo(Path).Length;
    public int Limit => Ext switch
    {
        "jpg" or "jpeg" or "png" or "webp" => 5, "gif"=>8, "mp4" or "webm"=>30,
        "zip" when Diagnostic=>5, "txt" or "log"=>2, _=>0
    };
    public bool Media => Ext is "jpg" or "jpeg" or "png" or "webp" or "gif" or "mp4" or "webm";
    public bool Fits(IEnumerable<FeedbackFile> items) => Size>0 && Size<=Limit*1048576L && items.Count()<5 && items.Sum(x=>x.Size)+Size<=40*1048576L;
}

internal sealed class FeedbackService
{
    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect=false })
    {
        BaseAddress=new Uri("https://feedback.myxmjy.top/api/v1/"),
        Timeout=TimeSpan.FromMinutes(3)
    };
    readonly string id=Guid.NewGuid().ToString("N");
    internal bool Uncertain {get;private set;}
    async Task<JsonElement> Send(HttpMethod method,string path,HttpContent? content,CancellationToken ct)
    {
        using var req=new HttpRequestMessage(method,path){Content=content};
        req.Headers.Add("X-Feedback-Id",id);
        using var result=await Client.SendAsync(req,ct);
        result.EnsureSuccessStatusCode();
        return await result.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
    }
    static StringContent Json(object data)=>new(JsonSerializer.Serialize(data),System.Text.Encoding.UTF8,"application/json");
    internal async Task<int> Check(CancellationToken ct) =>
        (await Send(HttpMethod.Get,"feedback/status",null,ct)).GetProperty("number").GetInt32();
    internal async Task<int> Submit(string kind,string title,string body,FeedbackFile[] files,IProgress<double> progress,CancellationToken ct)
    {
        if(Uncertain) return await Check(ct);
        var uploaded=0;
        try
        {
            var health=await Send(HttpMethod.Get,"health",null,ct);
            if(!health.TryGetProperty("attachments",out _)) throw new IOException();
            if(files.Length>0)
            {
                if(!health.GetProperty("attachments").GetBoolean()) throw new InvalidOperationException("附件服务未开启。请移除附件后提交文字，或导出到本地。");
                var metadata=files.Select(f=>new{ext=f.Ext,size=f.Size,diagnostic=f.Diagnostic,visible=f.Visible});
                await Send(HttpMethod.Post,"attachments/session",Json(new{files=metadata}),ct);
                long completed=0,total=files.Sum(f=>f.Size);
                foreach(var file in files)
                {
                    using var stream=File.OpenRead(file.Path);
                    if(stream.Length!=file.Size) throw new IOException();
                    ct.ThrowIfCancellationRequested();
                    await Send(HttpMethod.Put,"attachments/"+uploaded,new Upload(stream,n=>progress.Report((completed+n)*100d/total),ct),ct);
                    completed+=file.Size;
                    uploaded++;
                }
            }
            var data=Json(new{kind,title,body,publicConsent=true,attached=uploaded>0});
            ct.ThrowIfCancellationRequested();
            Uncertain=true;
            var reply=await Send(HttpMethod.Post,"feedback",data,ct);
            int number=reply.GetProperty("number").GetInt32();
            return number>0?number:throw new IOException();
        }
        catch(HttpRequestException ex) when(ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestEntityTooLarge)
        {
            Uncertain=false;
            throw;
        }
        finally
        {
            if(!Uncertain && uploaded>0) _=RemoveUploads(uploaded);
        }
    }
    async Task RemoveUploads(int count)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for(int i=0;i<count;i++)
            try { await Send(HttpMethod.Delete,"attachments/"+i,null,timeout.Token); } catch { }
    }
    sealed class Upload(Stream input,Action<long> report,CancellationToken token):HttpContent
    {
        protected override bool TryComputeLength(out long length){length=input.Length;return true;}
        protected override async Task SerializeToStreamAsync(Stream output,TransportContext? context)
        {
            byte[] buffer=new byte[65536];
            int read;
            while((read=await input.ReadAsync(buffer,token))>0)
            {
                await output.WriteAsync(buffer.AsMemory(0,read),token);
                report(input.Position);
            }
        }
    }
}
