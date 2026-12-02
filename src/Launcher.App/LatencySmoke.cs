using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Launcher.App.Services;

namespace Launcher.App;
public static partial class IntegrationSmoke
{
    public static async Task<int> RunLatencyAsync(string output)
    {
        using var workspace = new TemporaryData.TestWorkspace();
        var checks=new List<string>();
        try { await CheckNodeLatencyAsync((pass,name)=>{if(!pass)throw new InvalidOperationException(name);checks.Add(name);});AppPaths.WriteJson(output,new {Passed=checks.Count,Checks=checks,TestData=AppPaths.Root}); return 0; }
        catch(Exception ex) {AppPaths.WriteJson(output,new {Passed=checks.Count,Failed=ex.Message,TestData=AppPaths.Root});return 1;}
    }
    private static async Task CheckNodeLatencyAsync(Action<bool,string> assert)
    {
        await using var fixture=new LatencyFixture();
        await using var fast=new DelayRelay(fixture.Port,40);
        await using var slow=new DelayRelay(fixture.Port,280);
        await using var timeout=new DelayRelay(fixture.Port,2200);
        await using var entry=new DelayRelay(fast.Port,20);
        ProxyNode Node(int port,string auth="user:secret")=>NodeImporter.Parse($"http://{auth}@127.0.0.1:{port}#Fixture").Nodes.Single();
        var a=Node(fast.Port); var b=Node(slow.Port);var t=Node(timeout.Port);var bad=Node(fast.Port,"wrong:wrong");var dead=Node(FreePort());var e=Node(entry.Port);
        var chain=ProxyChain.Create("Fixture chain",e.Id,a.Id,[e,a]);
        var broken=new ProxyNode { ChainNodeIds=["missing-a","missing-b"] };
        List<ProxyNode> nodes=[a,b,t,bad,dead,chain,broken]; var all=nodes.Append(e).ToList();
        var results=new ConcurrentDictionary<string,NodeLatencyResult>(); var pid=0;var port=0;var authRequired=false;
        // v1.14.4 replaces lowercase http:// with its public HTTPS default. Uppercase is a loopback-fixture-only URL; production always uses HTTPS.
        var target=$"HTTP://127.0.0.1:{fixture.Port}/latency";
        await NodeLatencyProbe.RunAsync(nodes,all,(id,result)=>results[id]=result,CancellationToken.None,target,900,(p,c)=>
        {
            pid=c;port=p;
            using var client=new HttpClient(new SocketsHttpHandler { UseProxy=false });
            using var response=client.GetAsync($"http://127.0.0.1:{p}/version").GetAwaiter().GetResult();authRequired=response.StatusCode==HttpStatusCode.Unauthorized;
        });
        AppPaths.WriteJson(Path.Combine(AppPaths.Root,"latency-fixture.json"),new {Results=results,TargetRequests=fixture.Requests});
        assert(results[a.Id].HasDelay && results[b.Id].HasDelay && results[a.Id].Milliseconds < results[b.Id].Milliseconds,"Latency uses real HTTP/HEAD requests through individually selected authenticated proxy nodes");
        assert(results[t.Id].State==LatencyState.Timeout && results[bad.Id].State==LatencyState.Failed && results[dead.Id].State==LatencyState.Failed,"Latency distinguishes API timeout, rejected credentials and unreachable nodes without zero-ms success");
        assert(results[chain.Id].HasDelay && entry.Requests>0 && fast.Requests>=2 && fixture.Requests==3,"Chain latency traverses both hops; failed nodes never bypass their proxy to the target");
        assert(results[broken.Id].State==LatencyState.Invalid && authRequired,"Invalid chains are isolated and the loopback latency API rejects unauthenticated access");
        assert(!ProcessTools.IsAlive(pid,GetStarted(pid)) && await LatencyPortClosed(port),"Finishing a latency batch releases its isolated core and controller port");
        using var cancel=new CancellationTokenSource(); var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var cancelled=false;
        var pending=NodeLatencyProbe.RunAsync([t],all,(_,result)=>{if(result.State==LatencyState.Running)entered.TrySetResult();},cancel.Token,target,8000,(p,c)=>{port=p;pid=c;});
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); cancel.Cancel();
        try { await pending; } catch(OperationCanceledException) { cancelled=true; }
        assert(cancelled && await LatencyPortClosed(port) && !Directory.EnumerateFiles(Path.Combine(AppPaths.Root,"latency"),"config.json",SearchOption.AllDirectories).Any(),"Cancelling active latency requests terminates the owned core and removes credential-bearing configs");
        await using var untrusted=new LatencyFixture(true);await using var tlsRelay=new DelayRelay(untrusted.Port,10);var tlsNode=Node(tlsRelay.Port);
        await NodeLatencyProbe.RunAsync([tlsNode],[tlsNode],(id,result)=>results[id]=result,CancellationToken.None,$"https://127.0.0.1:{untrusted.Port}/latency",900);
        assert(results[tlsNode.Id].State==LatencyState.Failed && untrusted.Requests==0,"HTTPS latency rejects an untrusted certificate without bypassing TLS verification");
        assert(!SessionController.PendingRecovery().Any(),"Unprivileged latency does not create environment recovery records or change network settings");
        await CheckClaudeProbeAsync(assert);
        await BenchmarkLatencyAsync(assert);
    }

    private static async Task CheckClaudeProbeAsync(Action<bool,string> assert)
    {
        await using var endpoint = new LatencyFixture(encrypted: true, responseStatus: 401);
        await using var healthy = new DelayRelay(endpoint.Port, 20);
        await using var timeout = new DelayRelay(endpoint.Port, 6000);
        var valid = NodeImporter.Parse($"http://user:secret@127.0.0.1:{healthy.Port}#Test").Nodes.Single();
        var denied = NodeImporter.Parse($"http://bad:bad@127.0.0.1:{healthy.Port}#Denied").Nodes.Single();
        var stalled = NodeImporter.Parse($"http://user:secret@127.0.0.1:{timeout.Port}#Timeout").Nodes.Single();
        var results = new ConcurrentDictionary<string,ClaudeConnectivity.Result>();
        var target = $"https://127.0.0.1:{endpoint.Port}/v1/models";
        using var trust = X509Certificate2.CreateFromPem(endpoint.Pem);
        var nodes = new[] { valid, denied, stalled };
        try { await NodeLatencyProbe.RunClaudeAsync(nodes, nodes, (id, result) => results[id] = result, CancellationToken.None, target, trust); }
        catch (IOException ex) { throw new IOException($"{ex.Message} (fixture: {endpoint.LastFailure}; relay requests: {healthy.Requests})", ex); }
        assert(results[valid.Id] is { Reachable: true, Code: 401 } && results[denied.Id].State == "failed" &&
            results[stalled.Id].State == "timeout" && endpoint.Requests == 1,
            $"Claude probe routes individually, classifies 401 and timeouts, and prevents bypass ({string.Join(", ", nodes.Select(node => results[node.Id].State))}; requests {endpoint.Requests})");
        await NodeLatencyProbe.RunClaudeAsync([valid], nodes, (id, result) => results[id] = result, CancellationToken.None, target);
        assert(results[valid.Id].State == "tls" && endpoint.Requests == 1, "Claude probe retains default HTTPS certificate verification");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var pending = NodeLatencyProbe.RunClaudeAsync([stalled], nodes, (_, result) =>
        {
            if (result.State == "running") started.TrySetResult();
        }, cancellation.Token, target, trust);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        var cancelled = false;
        try { await pending; }
        catch (OperationCanceledException) { cancelled = true; }
        assert(cancelled && Directory.GetDirectories(Path.Combine(AppPaths.Root, "latency")).Length == 0,
            "Cancelling a Claude probe removes its isolated core workspace");
    }
    private static async Task BenchmarkLatencyAsync(Action<bool,string> assert)
    {
        await using var origin=new LatencyFixture();
        await using var fast=new DelayRelay(origin.Port,40,benchmark:true);
        await using var stalled=new DelayRelay(origin.Port,9000,benchmark:true);
        var nodes=Enumerable.Range(0,24).Select(i=>NodeImporter.Parse($"http://bench-{i}:secret@127.0.0.1:{(i%2==0 ? stalled.Port : fast.Port)}#Benchmark").Nodes.Single()).ToList();
        async Task<(long TotalMs,long LastHealthyMs,ConcurrentDictionary<string,NodeLatencyResult> Results)> Run(int workers,int timeout)
        {
            var watch=Stopwatch.StartNew();long lastHealthy=0;var results=new ConcurrentDictionary<string,NodeLatencyResult>();
            await NodeLatencyProbe.RunAsync(nodes,nodes,(id,result)=>{results[id]=result;if(result.HasDelay)Interlocked.Exchange(ref lastHealthy,watch.ElapsedMilliseconds);},CancellationToken.None,$"HTTP://127.0.0.1:{origin.Port}/latency",timeout,parallelism:workers);
            return (watch.ElapsedMilliseconds,lastHealthy,results);
        }
        var legacy=await Run(4,8000);var current=await Run(NodeLatency.Parallelism,NodeLatency.TimeoutMs);
        assert(current.Results.Count==24 && current.Results.Values.Count(x=>x.HasDelay)==12 && current.Results.Values.Count(x=>x.State==LatencyState.Timeout)==12,"Fast batch preserves healthy results and distinguishes all stalled nodes");
        assert(current.TotalMs<legacy.TotalMs*0.65 && current.LastHealthyMs<legacy.LastHealthyMs*0.5,"Bounded 12-worker fast profile improves batch and healthy-node completion over the legacy 4-worker profile");
        var alias=NodeImporter.Parse(nodes[1].OutboundJson).Nodes.Single();var before=origin.Requests;var aliases=new ConcurrentDictionary<string,NodeLatencyResult>();
        await NodeLatencyProbe.RunAsync([nodes[1],alias],[nodes[1],alias],(id,result)=>aliases[id]=result,CancellationToken.None,$"HTTP://127.0.0.1:{origin.Port}/latency");
        assert(origin.Requests-before==1 && aliases.Count==2 && aliases.Values.All(x=>x.HasDelay),"Equivalent route aliases share one fresh network probe while retaining per-node results");
        AppPaths.WriteJson(Path.Combine(AppPaths.Root,"latency-performance.json"),new { Fixture="24 unique loopback HTTP routes: 12 healthy, 12 stalled", Legacy=new{Concurrency=4,TimeoutMs=8000,legacy.TotalMs,legacy.LastHealthyMs},Current=new{Concurrency=NodeLatency.Parallelism,TimeoutMs=NodeLatency.TimeoutMs,current.TotalMs,current.LastHealthyMs},Speedup=Math.Round((double)legacy.TotalMs/current.TotalMs,2),AliasRequests=origin.Requests-before,LiveNodesTested=false });
    }
    private static async Task<bool> LatencyPortClosed(int port) { for(var i=0;i<30;i++) {if(await IsPortClosedAsync(port))return true;await Task.Delay(50);}return false; }
    private static long GetStarted(int pid) { try { using var p=Process.GetProcessById(pid);return p.StartTime.ToUniversalTime().Ticks; } catch(ArgumentException) { return 0; } }
    private sealed class LatencyFixture:IAsyncDisposable
    {
        private readonly TcpListener listener=new(IPAddress.Loopback,0);private readonly CancellationTokenSource stop=new();private readonly Task loop;
        private readonly X509Certificate2 certificate;private int requests;
        public int Port {get;} public int Requests=>requests;public string Pem { get; }
        public string? LastFailure { get; private set; }
        private readonly bool encrypted;
        private readonly int responseStatus;
        public LatencyFixture(bool encrypted=false, int responseStatus=204)
        {
            this.encrypted=encrypted;
            this.responseStatus=responseStatus;
            var from=DateTimeOffset.UtcNow.AddMinutes(-5);
            var to=from.AddHours(2);
            using var authorityKey=RSA.Create(2048);
            var authority=new CertificateRequest("CN=Claude Link Probe Test CA",authorityKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
            authority.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign,true));
            using var issuer=authority.CreateSelfSigned(from,to);
            Pem=issuer.ExportCertificatePem();
            using var key=RSA.Create(2048);
            var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            var names=new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            using var leaf=request.Create(issuer,from.AddMinutes(1),to.AddMinutes(-1),RandomNumberGenerator.GetBytes(16));
            using var certificateWithKey=leaf.CopyWithPrivateKey(key);
            certificate=X509CertificateLoader.LoadPkcs12(certificateWithKey.Export(X509ContentType.Pfx),null);
            listener.Start();Port=((IPEndPoint)listener.LocalEndpoint).Port;loop=Listen();
        }
        private async Task Listen() { try { while(!stop.IsCancellationRequested) {var client=await listener.AcceptTcpClientAsync(stop.Token);_=Serve(client);} } catch(OperationCanceledException) { } }
        private async Task Serve(TcpClient client)
        {
            using(client)try { Stream tls=client.GetStream(); if(encrypted) {var ssl=new SslStream(tls);tls=ssl;await ssl.AuthenticateAsServerAsync(certificate);}
                var header=await ReadHeader(tls,stop.Token);
                if(header.StartsWith("HEAD /latency ") || header.StartsWith("GET /v1/models ")) Interlocked.Increment(ref requests);
                await Task.Delay(30,stop.Token);
                await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {responseStatus} Fixture\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),stop.Token);
            } catch(Exception ex) when(ex is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            { LastFailure=ex.GetBaseException().Message; }
        }
        public async ValueTask DisposeAsync() { stop.Cancel();listener.Stop();await loop;certificate.Dispose();stop.Dispose(); }
    }
    private static async Task<string> ReadHeader(Stream stream,CancellationToken token)
    {
        using var bytes=new MemoryStream();var one=new byte[1];
        while(bytes.Length<8192 && await stream.ReadAsync(one,token)>0) {bytes.WriteByte(one[0]);if(bytes.Length>=4 && Encoding.ASCII.GetString(bytes.GetBuffer(),(int)bytes.Length-4,4)=="\r\n\r\n")break;}
        return Encoding.ASCII.GetString(bytes.ToArray());
    }
    private sealed class DelayRelay:IAsyncDisposable
    {
        private readonly TcpListener listener=new(IPAddress.Loopback,0);private readonly CancellationTokenSource stop=new();private readonly Task loop;private readonly int target,delay;private int requests;
        public int Port {get;} public int Requests=>requests;
        private readonly List<string> acceptedCredentials;
        public DelayRelay(int target,int delay,bool benchmark=false) {this.target=target;this.delay=delay;acceptedCredentials=(benchmark ? Enumerable.Range(0,24).Select(x=>$"bench-{x}:secret") : new[]{"user:secret"}).Select(x=>Convert.ToBase64String(Encoding.UTF8.GetBytes(x))).ToList();listener.Start();Port=((IPEndPoint)listener.LocalEndpoint).Port;loop=Listen();}
        private async Task Listen() {try { while(!stop.IsCancellationRequested) {var client=await listener.AcceptTcpClientAsync(stop.Token);_=Serve(client);} } catch(OperationCanceledException) { } }
        private async Task Serve(TcpClient client)
        {
            using(client)try {
                var stream=client.GetStream();var header=await ReadHeader(stream,stop.Token);
                if(!acceptedCredentials.Any(header.Contains)) {await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n"),stop.Token);return;}
                Interlocked.Increment(ref requests);await Task.Delay(delay,stop.Token);using var upstream=new TcpClient();await upstream.ConnectAsync(IPAddress.Loopback,target,stop.Token);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"),stop.Token);
                await Task.WhenAny(stream.CopyToAsync(upstream.GetStream(),stop.Token),upstream.GetStream().CopyToAsync(stream,stop.Token));
            } catch(Exception ex) when(ex is IOException or SocketException or OperationCanceledException) { }
        }
        public async ValueTask DisposeAsync() {stop.Cancel();listener.Stop();await loop;stop.Dispose();}
    }
}
