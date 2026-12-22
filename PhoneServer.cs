using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Islet;

/// A small web page on the local network. It only runs while phone sharing is on,
/// only listens on the LAN address, and every URL needs a fresh random key.
public class PhoneServer(Func<List<string>> files, Action<string> received, Action<Remote.Command>? command = null, Func<List<string>>? apps = null)
{
    WebApplication? _app;
    public string? Url { get; private set; }
    public DateTime LastUsed { get; private set; }
    public static string Inbox => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Islet");

    public static IPAddress? LanAddress()
    {
        string[] fake = ["virtual", "vpn", "tap-", "wireguard", "tailscale", "hyper-v", "vmware", "zerotier"];
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet
                && !fake.Any(f => (n.Description + n.Name).Contains(f, StringComparison.OrdinalIgnoreCase)))
            .Select(n => n.GetIPProperties())
            .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
    }

    public async Task Start(IPAddress ip, bool remote = false)
    {
        await Stop();
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(o => { o.Listen(ip, 0); o.Limits.MaxRequestBodySize = null; });
        var app = b.Build();
        app.Use((ctx, next) =>
        {
            LastUsed = DateTime.Now;
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers.CacheControl = "no-store";
            return next(ctx);
        });
        if (remote)
        {
            app.UseWebSockets();
            app.MapGet($"/{key}", () => Results.Content(DeckPage(key, apps?.Invoke() ?? []), "text/html; charset=utf-8"));
            app.Map($"/{key}/ws", async (HttpContext ctx) =>
            {
                if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                try
                {
                    while (await Ws.Read(ws, app.Lifetime.ApplicationStopping) is { } m)
                    {
                        LastUsed = DateTime.Now;
                        if (Remote.Parse(m) is { } c) command?.Invoke(c);
                    }
                }
                catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or OperationCanceledException) { }
            });
        }
        else
        {
        app.MapGet($"/{key}", () => Results.Content(Page(key, files()), "text/html; charset=utf-8"));
        app.MapGet($"/{key}/f/{{i:int}}", (int i, string n) =>
        {
            // The name is checked too, so a stale page can't fetch a different file.
            var list = files();
            return i >= 0 && i < list.Count && Path.GetFileName(list[i]) == n && File.Exists(list[i])
                ? Results.File(list[i], "application/octet-stream", n, enableRangeProcessing: true) : Results.NotFound();
        });
        app.MapPost($"/{key}/up", async (string n, HttpRequest req) =>
        {
            Directory.CreateDirectory(Inbox);
            var part = Path.Combine(Inbox, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                await using (var f = File.Create(part)) await req.Body.CopyToAsync(f, req.HttpContext.RequestAborted);
                var dest = FreeName(Inbox, SafeName(n));
                File.Move(part, dest);
                received(dest);
                return Results.Ok();
            }
            finally { File.Delete(part); }
        });
        }
        await app.StartAsync();
        _app = app;
        LastUsed = DateTime.Now;
        Url = $"http://{ip}:{new Uri(app.Urls.First()).Port}/{key}";
    }

    public async Task Stop()
    {
        var app = _app;
        (_app, Url) = (null, null);
        if (app == null) return;
        using var cts = new CancellationTokenSource(1500);
        try { await app.StopAsync(cts.Token); } catch (OperationCanceledException) { }
        await app.DisposeAsync();
    }

    public static string SafeName(string n)
    {
        n = n.Replace('\\', '/').Split('/').Last();
        n = string.Concat(n.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
        if (n.Length > 120) n = n[..100] + Path.GetExtension(n);
        var stem = Path.GetFileNameWithoutExtension(n).ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && stem[..3] is "COM" or "LPT")) n = "_" + n;
        return n == "" ? "file" : n;
    }

    static string FreeName(string dir, string name)
    {
        var p = Path.Combine(dir, name);
        for (var i = 2; File.Exists(p); i++)
            p = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
        return p;
    }

    static string Page(string key, List<string> list)
    {
        var rows = string.Concat(list.Select((p, i) => (p, i)).Where(x => File.Exists(x.p)).Select(x =>
        {
            var n = Path.GetFileName(x.p);
            return $"<a class=row href=\"/{key}/f/{x.i}?n={Uri.EscapeDataString(n)}\" download><span>{WebUtility.HtmlEncode(n)}</span><small>{Size(new FileInfo(x.p).Length)}</small></a>";
        }));
        if (rows == "") rows = "<p>Nothing on the shelf yet. Drop files on the island, then reload this page.</p>";
        return $$"""
        <!doctype html><html lang=en><meta charset=utf-8><meta name=viewport content="width=device-width,initial-scale=1"><title>Islet</title>
        <style>body{margin:0;background:#0b0b0d;color:#f3f1ee;font:17px/1.4 system-ui,sans-serif;padding:28px 20px 60px;max-width:560px;margin:auto}
        h1{font-size:22px;margin:0 0 20px}h2{font-size:17px;margin:32px 0 10px}p{color:#a9a5a0}
        .row{display:flex;justify-content:space-between;gap:16px;padding:16px;margin-bottom:8px;border-radius:14px;background:#1b1b1f;color:inherit;text-decoration:none}
        .row span{overflow-wrap:anywhere}.row small{color:#a9a5a0;white-space:nowrap}
        label{display:block;text-align:center;padding:16px;border-radius:14px;background:#ffb27a;color:#26130a;font-weight:600}
        input{position:absolute;opacity:0}input:focus-visible+label{outline:3px solid #fff}</style>
        <h1>Files from your PC</h1>{{rows}}
        <h2>Send to your PC</h2><input type=file id=f multiple><label for=f>Choose files</label><p id=s role=status></p>
        <script>
        const f=document.getElementById('f'),s=document.getElementById('s');
        f.onchange=async()=>{const all=[...f.files];let ok=0;
          for(const x of all){s.textContent='Sending '+x.name+' ('+(ok+1)+' of '+all.length+')';
            try{const r=await fetch('/{{key}}/up?n='+encodeURIComponent(x.name),{method:'POST',body:x});if(!r.ok)throw 0;ok++}
            catch{s.textContent='Could not send '+x.name+'. Check that sharing is still on.';f.value='';return} }
          s.textContent=ok+(ok==1?' file':' files')+' sent. Look in Downloads, Islet on your PC.';f.value=''}
        </script></html>
        """;
    }

    static string DeckPage(string key, List<string> apps)
    {
        var tiles = string.Concat(apps.Select((a, i) => $"<button data-m='a {i}'>{WebUtility.HtmlEncode(a)}</button>"));
        return $$$"""
        <!doctype html><html lang=en><meta charset=utf-8><meta name=viewport content="width=device-width,initial-scale=1,maximum-scale=1"><title>Islet remote</title>
        <style>*{box-sizing:border-box}body{margin:0;background:#0b0b0d;color:#f3f1ee;font:16px/1.3 system-ui,sans-serif;height:100dvh;display:flex;flex-direction:column;gap:10px;padding:14px;touch-action:manipulation}
        #pad{flex:1;min-height:200px;border-radius:20px;background:#17171a;touch-action:none;display:grid;place-items:center;color:#a9a5a0;text-align:center;user-select:none;-webkit-user-select:none}
        .r{display:flex;gap:8px;flex-wrap:wrap}button{flex:1 1 60px;min-height:48px;border:0;border-radius:14px;background:#26262b;color:inherit;font:inherit;padding:0 10px}button:active{background:#ffb27a;color:#26130a}
        input{width:100%;height:48px;border:0;border-radius:14px;background:#17171a;color:inherit;font:inherit;padding:0 16px}#s{margin:0;color:#a9a5a0;font-size:14px}</style>
        <p id=s role=status>Connecting</p><div id=pad>Slide to move, tap to click<br>Two fingers scroll, two-finger tap right-clicks</div>
        <div class=r><button data-m="k prev">Previous</button><button data-m="k play">Play or pause</button><button data-m="k next">Next</button></div>
        <div class=r><button data-m="k voldown">Quieter</button><button data-m="k mute">Mute</button><button data-m="k volup">Louder</button></div>
        <div class=r>{{{tiles}}}</div><input id=t placeholder="Type on your PC" autocomplete=off autocapitalize=off autocorrect=off spellcheck=false>
        <script>
        const s=document.getElementById('s'),pad=document.getElementById('pad'),t=document.getElementById('t');let w;
        function go(){w=new WebSocket('ws://'+location.host+'/{{{key}}}/ws');w.onopen=()=>s.textContent='Connected to your PC';w.onclose=()=>{s.textContent='Not connected. Is the remote still on?';setTimeout(go,2000)}}go();
        const send=m=>{if(w.readyState==1)w.send(m)};
        document.querySelectorAll('button').forEach(b=>b.onclick=()=>send(b.dataset.m));
        let last=null,start=0,moved=0,most=0,acc=0;
        const mid=e=>{let x=0,y=0;for(const p of e.touches){x+=p.clientX;y+=p.clientY}return[x/e.touches.length,y/e.touches.length]};
        pad.addEventListener('touchstart',e=>{e.preventDefault();if(e.touches.length==1){start=Date.now();moved=0;most=0}most=Math.max(most,e.touches.length);last=mid(e)},{passive:false});
        pad.addEventListener('touchmove',e=>{e.preventDefault();const p=mid(e),dx=p[0]-last[0],dy=p[1]-last[1];last=p;moved+=Math.abs(dx)+Math.abs(dy);
          if(e.touches.length>1){acc+=dy*4;const n=Math.trunc(acc);acc-=n;if(n)send('s '+n)}else if(most<2){const k=1.2+Math.min(2,Math.hypot(dx,dy)/12);send('m '+Math.round(dx*k)+' '+Math.round(dy*k))}},{passive:false});
        pad.addEventListener('touchend',e=>{e.preventDefault();if(e.touches.length){last=mid(e);return}if(moved<10&&Date.now()-start<300)send(most>1?'c r':'c l')},{passive:false});
        t.addEventListener('keydown',e=>{if(e.key=='Enter'){send('k enter');t.value=''}else if(e.key=='Backspace'&&!t.value)send('k back')});
        t.addEventListener('input',e=>{if(e.inputType=='deleteContentBackward')send('k back');else if(e.data)send('t '+e.data)});
        </script></html>
        """;
    }

    static string Size(long b) => b >= 1L << 30 ? $"{b / 1073741824.0:0.0} GB" : b >= 1 << 20 ? $"{b / 1048576.0:0.0} MB" : $"{Math.Max(1, b / 1024)} KB";
}
