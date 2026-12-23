using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
namespace ServerManager {
internal sealed class TestConfig {public int Port {get;set;}public int TargetPort {get;set;}public string Password {get;set;}public string Passphrase {get;set;}public string Key {get;set;}public string EncryptedKey {get;set;}public string WrongHostKeys {get;set;}public string Root {get;set;}}
internal static class Tests {
    static int checks;static void Check(bool yes,string label){if(!yes)throw new Exception(label);checks++;Console.WriteLine("PASS "+label);}
    static void Fails(Action action,string code,string label){try{action();throw new Exception("Expected "+code);}catch(AccessException ex){Check(ex.Code==code,label+" ["+ex.Code+"]");}}
    public static int Main(string[] args){
        if(args.Length==3&&args[0]=="--parallel-worker"){
            var worker=new Store(args[1],args[2]);
            var result=worker.Run("test-password","wait-for-peer",false,100);
            Console.WriteLine(result.code);
            return result.success&&result.stdout=="peer-finished"?0:1;
        }
        Console.OutputEncoding=new UTF8Encoding(false);Console.InputEncoding=new UTF8Encoding(true);var cfg=Store.Parse<TestConfig>(Console.In.ReadToEnd());var store=new Store(cfg.Root,"ServerManagerTest/"+Guid.NewGuid().ToString("N")+"/");
        try{
            StdinTest();
            KeyAclTest();
            Fails(()=>Store.ValidateAlias("a\n"),"INVALID_ALIAS","reject newline alias");Fails(()=>Store.ValidateAlias("-bad"),"INVALID_ALIAS","reject SSH option alias");
            var p=new Profile{Alias="test-password",Group="中文分组",Host="127.0.0.1",Port=cfg.Port,User="tester",Auth="password",SudoSame=true};
            var bad=Store.Parse<Profile>(Store.Json(p));bad.Host="localhost\nProxyCommand anything";Fails(()=>Store.Validate(bad,false),"INVALID_HOST","reject SSH config injection");
            p.HostKeys=Engine.Scan(p);Check(p.HostKeys.Contains("ssh-rsa"),"real OpenSSH keyscan against loopback SSH");Check(Engine.Fingerprints(p.HostKeys).Contains("SHA256:"),"public key fingerprint");ScanFallbackTests(p);
            store.Save(p,null,cfg.Password,null,null,false,s=>{});Check(store.List().Count==1,"password SSH + sudo verification and atomic save");
            var old=store.Read(p.Alias);Check(old.SudoSame&&old.SudoRef!=null,"sudo same-password saved");
            Check(!File.ReadAllText(store.ProfilePath(p.Alias)).Contains(cfg.Password),"password absent from JSON");Check(!Directory.GetFiles(cfg.Root,"*",SearchOption.AllDirectories).Any(f=>File.ReadAllText(f).Contains(cfg.Password)),"password absent from configuration files");
            var status=store.Named(p.Alias,"status",15);Check(status.success&&status.stdout.Contains("Linux"),"headless named status over real SSH");
            var once=store.Run(p.Alias,"printf exact-one-off",false,15);Check(once.success&&once.stdout.Contains("exact-one-off"),"one-off command over real SSH");Check(store.Read(p.Alias).Operations.Count==0,"one-off leaves no permanent operation");
            var rc=store.Run(p.Alias,"exit 37",false,15);Check(!rc.success&&rc.remoteExitCode==37,"real remote exit code");
            var timeout=store.Run(p.Alias,"sleep 5",false,1);Check(timeout.code=="TIMEOUT"&&timeout.remoteStateUnknown,"timeout terminates SSH tree and marks remote uncertain");
            var edit=Store.Parse<Profile>(Store.Json(old));edit.Group="修改分组";store.Save(edit,old,null,null,null,false,s=>{});Check(store.Read(p.Alias).Group=="修改分组","blank secret preserves credentials");
            old=store.Read(p.Alias);edit=Store.Parse<Profile>(Store.Json(old));edit.Group="must-rollback";Fails(()=>store.Save(edit,old,cfg.Password+"wrong",null,null,false,s=>{}),"AUTH_REJECTED","failed edit reports password rejection");Check(store.Read(p.Alias).Revision==old.Revision,"failed edit restores exact old revision");Check(store.Named(p.Alias,"status",15).success,"old credential remains usable after rollback");
            edit=Store.Parse<Profile>(Store.Json(old));edit.SudoSame=false;Fails(()=>store.Save(edit,old,null,null,cfg.Password+"wrong",false,s=>{}),"SUDO_FAILED","SSH success + sudo failure identified");Check(store.Read(p.Alias).Revision==old.Revision,"sudo failure rolls back edit");
            edit=Store.Parse<Profile>(Store.Json(old));edit.User="different";Fails(()=>store.Save(edit,old,null,null,null,false,s=>{}),"CREDENTIAL_MISSING","changed account does not inherit login secret");
            var newBad=Store.Parse<Profile>(Store.Json(old));newBad.Alias="new-failure";newBad.HostKeys=old.HostKeys.Replace(old.Alias,newBad.Alias);Fails(()=>store.Save(newBad,null,"wrong",null,null,false,s=>{}),"AUTH_REJECTED","new failure reports SSH failure");Check(!File.Exists(store.ProfilePath(newBad.Alias)),"failed new connection creates no profile");
            var mismatch=Store.Parse<Profile>(Store.Json(old));mismatch.HostKeys=cfg.WrongHostKeys.Replace("wrong-host",old.Alias);var secret=store.LoadSecrets(old);try{Check(Engine.Execute(mismatch,secret,"true",false,15).code=="HOST_KEY_MISMATCH","changed host key is rejected");}finally{secret.Clear();}
            var k=new Profile{Alias="test-key",Group="中文分组",Host="127.0.0.1",Port=cfg.Port,User="tester",Auth="key",KeyPath=cfg.Key,HostKeys=p.HostKeys.Replace(p.Alias,"test-key")};store.Save(k,null,null,null,null,false,s=>{});Check(store.Named(k.Alias,"status",15).success,"unencrypted private key real SSH");
            var ek=Store.Parse<Profile>(Store.Json(k));ek.Alias="test-encrypted";ek.KeyPath=cfg.EncryptedKey;ek.HostKeys=p.HostKeys.Replace(p.Alias,ek.Alias);store.Save(ek,null,null,cfg.Passphrase,null,false,s=>{});Check(store.Named(ek.Alias,"status",15).success,"encrypted private key + private askpass pipe real SSH");
            var encrypted=store.Read(ek.Alias);var wrongPhrase=Store.Parse<Profile>(Store.Json(encrypted));Fails(()=>store.Save(wrongPhrase,encrypted,null,"wrong-phrase",null,false,s=>{}),"PASSPHRASE_WRONG","wrong private-key passphrase distinct");
            var classification=Engine.Classify("Load key: invalid format\nPermission denied (publickey).",k,new Secrets(),false,255);Check(classification.code=="KEY_FORMAT","specific key error wins over final generic denial");
            var missing=Store.Parse<Profile>(Store.Json(encrypted));missing.Alias="missing-phrase";missing.HostKeys=encrypted.HostKeys.Replace(encrypted.Alias,missing.Alias);Fails(()=>store.Save(missing,null,null,null,null,false,s=>{}),"PASSPHRASE_MISSING","missing private-key passphrase distinct");
            SftpTest(p,cfg);
            PortForwardTest(store,p.Alias,cfg.TargetPort);
            ParallelCalls(store,p.Alias,k.Alias);
            var originalKey=store.Read(k.Alias);
            var staleKey=Store.Parse<Profile>(Store.Json(originalKey));
            var newerKey=Store.Parse<Profile>(Store.Json(originalKey));newerKey.Group="并行修改";
            bool updated=false;
            Fails(()=>store.Save(staleKey,originalKey,null,null,null,false,message=>{
                if(updated)return;
                updated=true;
                System.Threading.Tasks.Task.Run(()=>store.Save(newerKey,originalKey,null,null,null,false,s=>{})).GetAwaiter().GetResult();
            }),"PROFILE_CHANGED","concurrent save can commit during validation and rejects stale writer");
            Check(store.Read(k.Alias).Revision==newerKey.Revision,"concurrent winner is preserved");
            edit=Store.Parse<Profile>(Store.Json(old));edit.SudoSame=false;store.Save(edit,old,null,null,null,false,s=>{});Check(store.Read(p.Alias).SudoRef!=null,"turning off same-password preserves sudo");
            old=store.Read(p.Alias);edit=Store.Parse<Profile>(Store.Json(old));store.Save(edit,old,null,null,null,true,s=>{});Check(store.Read(p.Alias).SudoRef==null,"explicit sudo removal");
            var changed=Store.Parse<Profile>(Store.Json(old));Fails(()=>store.Save(changed,old,null,null,null,false,s=>{}),"PROFILE_CHANGED","stale editor cannot overwrite newer profile");
            Check(Engine.Quote("space 中文\\\"tail\\")=="\"space 中文\\\\\\\"tail\\\\\"","Win32 argument escaping");
            foreach(var item in store.List())store.Delete(item);Check(store.List().Count==0,"delete only isolated profiles and owned credentials");
            Console.WriteLine("PASSED "+checks+" checks");return 0;
        }catch(AccessException ex){Console.WriteLine("FAIL "+ex.Code+" "+ex.Message+"\n"+ex.StackTrace);return 1;}catch(Exception ex){Console.WriteLine("FAIL "+ex.Message+"\n"+ex.StackTrace);return 1;}
        finally{try{Forwarding.StopAll(store);foreach(var item in store.List())store.Delete(item);store.Recover();}catch{}}
    }
    static int FreePort(){var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);listener.Start();int port=((System.Net.IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();return port;}
    static string ForwardRequest(int port,string value){using(var client=new System.Net.Sockets.TcpClient()){client.ReceiveTimeout=5000;client.SendTimeout=5000;client.Connect("127.0.0.1",port);var stream=client.GetStream();var bytes=Encoding.UTF8.GetBytes(value);stream.Write(bytes,0,bytes.Length);stream.Flush();var result=new byte[256];int n=stream.Read(result,0,result.Length);return Encoding.UTF8.GetString(result,0,n);}}
    static void PortForwardTest(Store store,string alias,int targetPort){
        int occupied=FreePort();var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,occupied);listener.Start();try{Fails(()=>Forwarding.Start(store,alias,occupied,targetPort),"LOCAL_PORT_IN_USE","mapping reports occupied local ports");}finally{listener.Stop();}
        int firstPort=FreePort(),secondPort=FreePort();var first=Forwarding.Start(store,alias,firstPort,targetPort);
        Check(first.localAddress=="127.0.0.1"&&first.localPort==firstPort&&first.remotePort==targetPort,"SSH mapping binds only to loopback");
        var repeated=Forwarding.Start(store,alias,firstPort,targetPort);Check(repeated.id==first.id,"repeated identical mapping start is idempotent");
        var second=Forwarding.Start(store,alias,secondPort,targetPort);Check(second.id!=first.id&&Forwarding.List(store).Count==2,"independent mappings run concurrently");
        Check(ForwardRequest(firstPort,"first")=="echo:first"&&ForwardRequest(secondPort,"second")=="echo:second","mapped TCP data reaches the remote loopback service");
        Check(Forwarding.Stop(store,first.id)&&Forwarding.List(store).Count==1,"stopping one mapping preserves the other");
        var replacement=Forwarding.Start(store,alias,firstPort,targetPort);Check(replacement.localPort==firstPort,"stopping a mapping releases its local port");
        var dropped=store.Run(alias,"drop-forward",false,15);Check(dropped.success&&System.Threading.SpinWait.SpinUntil(()=>Forwarding.List(store).Count==1,10000),"unexpected SSH disconnect cleans only its mapping record");
        var remaining=Forwarding.List(store).Single();Check(Forwarding.Stop(store,remaining.id)&&Forwarding.List(store).Count==0,"remaining mapping stops independently after a peer disconnect");
        Check(!Forwarding.Stop(store,second.id)&&!Forwarding.Stop(store,replacement.id),"stopping disconnected mappings is safe and idempotent");
        Fails(()=>Forwarding.Start(store,alias,0,targetPort),"INVALID_PORT","mapping rejects invalid local ports");
    }
    static void ParallelCalls(Store store,string alias,string other){
        var marker=Path.Combine(store.Root,"peer-ready");
        var start=Engine.StartInfo(typeof(Tests).Assembly.Location,new[]{"--parallel-worker",store.Root,store.Prefix});
        using(var child=System.Diagnostics.Process.Start(start)){
            try{
                if(!System.Threading.SpinWait.SpinUntil(()=>File.Exists(marker)||child.HasExited,30000))
                    throw new TimeoutException("SSH worker did not start within 30 seconds");
                if(child.HasExited)throw new Exception("SSH worker exited early: "+child.StandardOutput.ReadToEnd());
                Check(File.Exists(marker),"worker is waiting on the SSH server");
                Check(store.List().Count>=2,"listing during a remote command");
                var same=store.Named(alias,"status",30);
                Check(same.success&&same.stdout.Contains("Linux"),"another process runs status on the same alias: "+same.code);
                var different=store.Run(other,"release-peer",false,30);
                Check(different.success,"independent one-off on a different alias releases the waiting command: "+different.code);
                Check(child.WaitForExit(20000)&&child.ExitCode==0,"parallel commands return separate output");
            }finally{
                File.Delete(marker);
                if(!child.HasExited)child.WaitForExit(20000);
            }
        }
    }
    static void KeyAclTest(){
        var root=Path.Combine(Path.GetTempPath(),"ServerManagerAclTest-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var path=Path.Combine(root,"synthetic.key");const string contents="synthetic key data";
        try{
            File.WriteAllText(path,contents);var acl=File.GetAccessControl(path);acl.SetAccessRuleProtection(true,false);
            foreach(FileSystemAccessRule rule in acl.GetAccessRules(true,true,typeof(SecurityIdentifier)))acl.RemoveAccessRuleSpecific(rule);
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid,null),FileSystemRights.ReadAndExecute,AccessControlType.Allow));File.SetAccessControl(path,acl);
            Fails(()=>Store.CheckKeyAcl(path),"KEY_ACL_BROAD","broad private-key ACL requires authorization");
            Store.RestrictKeyAcl(path);Store.CheckKeyAcl(path);Check(true,"private-key ACL can be restricted");
            var repaired=File.GetAccessControl(path);var allowed=repaired.GetAccessRules(true,false,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(r=>((SecurityIdentifier)r.IdentityReference).Value).Distinct().ToArray();
            Check(repaired.AreAccessRulesProtected&&allowed.Length==3&&allowed.Contains(WindowsIdentity.GetCurrent().User.Value)&&allowed.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null).Value)&&allowed.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null).Value),"restricted ACL keeps only the current user, SYSTEM, and administrators");
            Check(File.ReadAllText(path)==contents,"restricting key ACL leaves file contents unchanged");
        }finally{try{Directory.Delete(root,true);}catch{}}
    }
    static void ScanFallbackTests(Profile p){
        const string unsupported="choose_kex: unsupported KEX method sntrup761x25519-sha512@openssh.com";bool retried=false;
        var keys=Engine.ResolveScan(p,new ProcessOutput{Exit=1,Err=unsupported},()=>{retried=true;return new ProcessOutput{Exit=0,Out=p.HostKeys,Err=""};});
        Check(retried&&keys==p.HostKeys,"unsupported Windows KEX uses the compatible scanner without changing keys");
        retried=false;keys=Engine.ResolveScan(p,new ProcessOutput{Exit=0,Out=p.HostKeys},()=>{retried=true;return null;});
        Check(!retried&&keys==p.HostKeys,"working native keyscan does not invoke another scanner");
        Fails(()=>Engine.ResolveScan(p,new ProcessOutput{Exit=1,Err=unsupported},()=>null),"KEYSCAN_CLIENT_UNSUPPORTED","missing compatible scanner reports client compatibility rather than password failure");
        Fails(()=>Engine.ResolveScan(p,new ProcessOutput{Exit=1,Timeout=true},()=>{throw new Exception("unexpected retry");}),"KEYSCAN_TIMEOUT","keyscan timeout is identified");
        Fails(()=>Engine.ResolveScan(p,new ProcessOutput{Exit=1,Err="Connection refused"},()=>{throw new Exception("unexpected retry");}),"CONNECTION_REFUSED","keyscan connection refusal is identified");
        Fails(()=>Engine.ResolveScan(p,new ProcessOutput{Exit=1,Err="no matching key exchange method found"},()=>{throw new Exception("unexpected retry");}),"ALGORITHM_MISMATCH","algorithm mismatch never enables weaker algorithms");
        Fails(()=>Engine.ResolveScan(p,new ProcessOutput{Exit=1,Err=unsupported},()=>{throw new System.ComponentModel.Win32Exception(5);}),"KEYSCAN_HELPER_UNAVAILABLE","blocked compatible scanner reports a local dependency failure");
    }
    static void StdinTest(){
        var executable=Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
        var arguments=new[]{"-NoLogo","-NoProfile","-Command","$stream=[Console]::OpenStandardInput();$buffer=New-Object IO.MemoryStream;$stream.CopyTo($buffer);[Console]::Write([Convert]::ToBase64String($buffer.ToArray()))"};
        var input="synthetic stdin 中文\n";
        var result=Engine.Process(Engine.StartInfo(executable,arguments),15,input);
        Check(result.Exit==0&&result.Out==Convert.ToBase64String(new UTF8Encoding(false).GetBytes(input)),"stdin uses exact UTF-8 bytes without a console BOM");
        result=Engine.Process(Engine.StartInfo(executable,arguments),15);
        Check(result.Exit==0&&result.Out=="","empty stdin has no encoding preamble");
    }
    static void SftpTest(Profile p,TestConfig cfg){var path=Path.Combine(cfg.Root,"sftp_hosts");File.WriteAllText(path,p.HostKeys);try{using(var ask=new Askpass(p,new Secrets{Login=cfg.Password})){var aa=Engine.Options(p,path,true);aa.Add(p.User+"@"+p.Host);var info=Engine.StartInfo(Engine.Ssh("sftp"),aa);info.EnvironmentVariables["SSH_ASKPASS"]=Path.Combine(Engine.Bin,"server-askpass.exe");info.EnvironmentVariables["SSH_ASKPASS_REQUIRE"]="force";info.EnvironmentVariables["DISPLAY"]="ServerManager";info.EnvironmentVariables["SERVERMANAGER_PIPE"]=ask.Name;
        Check(!info.Arguments.Contains(cfg.Password)&&!info.EnvironmentVariables.Values.Cast<string>().Any(v=>v.Contains(cfg.Password)),"synthetic secret absent from process arguments and environment");
        var rr=Engine.Process(info,15,"pwd\nquit\n");Check(rr.Exit==0&&rr.Out.Contains("/"),"real OpenSSH SFTP session reuses saved-password pipe");}}finally{File.Delete(path);}}
}
}
