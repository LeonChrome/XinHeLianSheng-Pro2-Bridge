using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Y700Switch2V60Viiper;

namespace Pro2WirelessExperiment;

public sealed class RadioDriverLease:IAsyncDisposable
{
    private readonly Action<string> log;
    private readonly Process? guard;
    private readonly SemaphoreSlim gate=new(1,1);
    public string StateDirectory {get;}
    public string InstanceId {get;}
    public bool Prepared {get;private set;}
    public bool Restored {get;private set;}
    private RadioDriverLease(string state,string instance,Process? helper,Action<string> trace)
    {StateDirectory=state;InstanceId=instance;guard=helper;log=trace;}
    public static string Root=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PRO2WirelessReceiverControlBoard","radio");
    public static async Task<string> InspectAsync(string instance,CancellationToken token,string? runtimeDirectory=null)
    {
        string helper=Path.Combine(runtimeDirectory??AppContext.BaseDirectory,"RadioDriver.ps1");
        if(!File.Exists(helper))throw new FileNotFoundException("蓝牙转发组件缺失，请重新启动助手；独立实验包需完整解压。",helper);
        var info=PowerShell(helper,false);Add(info,"-Operation","Inspect","-InstanceId",instance);
        info.RedirectStandardOutput=info.RedirectStandardError=true;
        using var process=Process.Start(info)??throw new IOException("无法启动发射器检查。");
        Task<string> output=process.StandardOutput.ReadToEndAsync(token),error=process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        if(process.ExitCode!=0)throw new IOException("发射器检查失败："+await error);
        return await output;
    }
    internal static async Task CheckBindingAsync(WirelessRelayRadio radio,string runtimeDirectory,CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var parsed=JsonDocument.Parse(await InspectAsync(radio.InstanceId,deadline.Token,runtimeDirectory));
            var inspection=parsed.RootElement;
            var actual=inspection.GetProperty("radio");
            if(!string.Equals(actual.GetProperty("instance").GetString(),radio.InstanceId,StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(actual.GetProperty("service").GetString(),radio.Service,StringComparison.OrdinalIgnoreCase) ||
               actual.GetProperty("problem_code").GetInt32()!=radio.ProblemCode ||
               (radio.DriverVersion.Length>0 && actual.GetProperty("version").GetString()!=radio.DriverVersion))
                throw new IOException("发射器状态或驱动已变化。请刷新后重试。");
            string inf=actual.GetProperty("inf").GetString() ?? "";
            if(!System.Text.RegularExpressions.Regex.IsMatch(inf,@"\Aoem[0-9]+\.inf\z",System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new IOException("当前系统蓝牙驱动无法按本工具的备份流程安全切换。请选择已就绪的 WinUSB 发射器。");
            if(!inspection.GetProperty("known_binding_available").GetBoolean())
                throw new IOException("未通过本机 WinUSB 绑定包检查。请选择已就绪的发射器，或切回本机电脑。未修改驱动。"+
                    inspection.GetProperty("error").GetString());
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        {throw new IOException("发射器只读检查超时，请等待设备稳定后刷新重试。未修改驱动。");}
    }

    public static async Task<RadioDriverLease?> PrepareAsync(WirelessRelayRadio radio,Action<string> log,CancellationToken token,string? runtimeDirectory=null,bool continuous=false,bool upstreamSwitch=false)
    {
        if(radio.Ready)return null; // Never restore a WinUSB configuration we did not change.
        if(!radio.CanPrepare)throw new NotSupportedException("所选蓝牙尚无可用外发后端，未修改驱动。可选已支持的 Realtek / Actions。");
        runtimeDirectory=Path.GetFullPath(runtimeDirectory??AppContext.BaseDirectory);
        await CheckBindingAsync(radio,runtimeDirectory,token);
        token.ThrowIfCancellationRequested();
        string state=Path.Combine(Root,DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+"-"+Guid.NewGuid().ToString("N")[..6]);
        CreatePrivate(state);
        string helper=Path.Combine(state,"RadioDriver.ps1");
        File.Copy(Path.Combine(runtimeDirectory,"RadioDriver.ps1"),helper);
        WriteRestoreLauncher(state,radio.InstanceId,helper);
        using var owner=Process.GetCurrentProcess();
        var info=PowerShell(helper,true);
        Add(info,"-Operation","Prepare","-InstanceId",radio.InstanceId,"-StateDirectory",state,"-OwnerPid",Environment.ProcessId.ToString(),"-OwnerStartTicks",owner.StartTime.ToUniversalTime().Ticks.ToString());
        Add(info,"-BackendPath",Path.Combine(runtimeDirectory,upstreamSwitch?ExperimentSession.UpstreamFilename:"pro2-wireless-pro1-radio.exe"),"-MaxMinutes",continuous?"0":"12");
        log("[RADIO_PREPARE] instance="+radio.InstanceId+" state="+state+" backup=current_windows_driver scope=exact_instance system_bluetooth_temporarily_unavailable=true restore=automatic_and_cmd");
        Process? helperProcess;
        try{helperProcess=Process.Start(info)??throw new IOException("未能启动管理员准备程序。");}
        catch(Win32Exception e)when(e.NativeErrorCode==1223){throw new IOException("已取消管理员授权，发射器驱动未切换。",e);}
        var lease=new RadioDriverLease(state,radio.InstanceId,helperProcess,log);
        try
        {
            using var bounded=CancellationTokenSource.CreateLinkedTokenSource(token);bounded.CancelAfter(TimeSpan.FromSeconds(90));
            while(true)
            {
                bounded.Token.ThrowIfCancellationRequested();
                if(await ReadResultAsync(Path.Combine(state,"error.json")) is {} error)
                {using(error)throw new IOException("发射器准备失败："+error.RootElement.GetProperty("error").GetString()+"。诊断与恢复文件："+state);}
                if(await ReadResultAsync(Path.Combine(state,"ready.json")) is {} ready)
                {
                    using(ready)
                    {
                        if(!ready.RootElement.GetProperty("success").GetBoolean())throw new IOException("管理员准备未确认成功。");
                    }
                    if(await ReadResultAsync(Path.Combine(state,"restore-result.json")) is {} restored)
                    {using(restored)throw new IOException("所选发射器在准备后已恢复原驱动；请查看 "+state);}
                    lease.Prepared=true;
                    log("[RADIO_PREPARE_READY] instance="+radio.InstanceId+" backup="+state+" guard_pid="+helperProcess.Id);
                    return lease;
                }
                if(helperProcess.HasExited)throw new IOException("管理员准备程序已退出（"+helperProcess.ExitCode+"），请查看备份目录 driver.log："+state);
                await Task.Delay(200,bounded.Token);
            }
        }
        catch(Exception ex)
        {
            // Never report recovery solely on a request file. The guard can still
            // be working, even if the initiating UI operation has been cancelled.
            try { await File.WriteAllTextAsync(Path.Combine(state,"restore.request"),"prepare_aborted",CancellationToken.None); }
            catch(Exception signalError) when(signalError is IOException or UnauthorizedAccessException)
            { throw new IOException("恢复请求未写入。请检查所选适配器并查看本次备份目录 "+state,signalError); }
            finally { helperProcess.Dispose(); }
            log("[RADIO_PREPARE_ABORTED] restore_requested=true state="+state+" error="+ex.Message);
            if(ex is OperationCanceledException && token.IsCancellationRequested)throw;
            if(ex is OperationCanceledException)
                throw new IOException("发射器准备超时，已请求恢复。请等待并刷新，若未恢复请查看 "+state,ex);
            throw;
        }
    }
    public void RecordRadio(Process child)
    {
        if(!Prepared)return;
        string record=Path.Combine(StateDirectory,"radio-process.json");
        string temporary=record+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temporary,JsonSerializer.Serialize(new
                {pid=child.Id,start_ticks=child.StartTime.ToUniversalTime().Ticks,exe=child.StartInfo.FileName}));
            File.Move(temporary,record,true);
        }
        finally{File.Delete(temporary);}
    }
    public async Task RestoreAsync()
    {
        await gate.WaitAsync();
        try
        {
            if(Restored)return;
            await File.WriteAllTextAsync(Path.Combine(StateDirectory,"restore.request"),"owner_stop");
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(75));
            while(true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if(await ReadResultAsync(Path.Combine(StateDirectory,"restore-result.json")) is {} result)
                {
                    using(result)
                    {
                        Restored=result.RootElement.GetProperty("success").GetBoolean();
                        if(!Restored)throw new IOException("系统蓝牙恢复未完成，请运行备份目录中的 Restore-Bluetooth.cmd。目录："+StateDirectory);
                    }
                    log("[RADIO_RESTORED] instance="+InstanceId+" original_driver_verified=true state="+StateDirectory);return;
                }
                await Task.Delay(250,timeout.Token);
            }
        }
        catch(OperationCanceledException){throw new IOException("等待系统蓝牙恢复超时；请运行 "+Path.Combine(StateDirectory,"Restore-Bluetooth.cmd"));}
        finally{gate.Release();}
    }
    public async ValueTask DisposeAsync(){await RestoreAsync();guard?.Dispose();}
    public static async Task RestoreLatestAsync(string instance,Action<string> log,CancellationToken token)
    {
        if(!Directory.Exists(Root))throw new IOException("没有本工具创建的当前系统驱动备份。");
        foreach(var state in Directory.GetDirectories(Root).OrderByDescending(p=>p))
        {
            var record=await ReadResultAsync(Path.Combine(state,"baseline.json"));
            if(record==null)continue;
            using(record)
            {
                if(!string.Equals(record.RootElement.GetProperty("adapter").GetProperty("instance").GetString(),instance,StringComparison.OrdinalIgnoreCase))continue;
            }
            if(await ReadResultAsync(Path.Combine(state,"restore-result.json")) is {} old)
            {using(old)if(old.RootElement.TryGetProperty("success",out var success)&&success.GetBoolean())continue;}
            await File.WriteAllTextAsync(Path.Combine(state,"restore.request"),"manual_restore",token);
            var info=PowerShell(Path.Combine(state,"RadioDriver.ps1"),true);Add(info,"-Operation","Restore","-InstanceId",instance,"-StateDirectory",state);
            using var process=Process.Start(info)??throw new IOException("未能启动恢复程序。");
            // A live guard may restore first; the exact helper refuses competing
            // ownership. Read the result, not just the helper process exit code.
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(75));
            while(true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if(await ReadResultAsync(Path.Combine(state,"restore-result.json")) is {} result)
                {using(result){if(!result.RootElement.GetProperty("success").GetBoolean())throw new IOException("恢复失败，请查看 "+state);log("[RADIO_MANUAL_RESTORED] instance="+instance+" backup="+state);return;}}
                await Task.Delay(300,timeout.Token);
            }
        }
        throw new IOException("没有找到这只发射器需要恢复的备份。");
    }
    private static void CreatePrivate(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);using var user=WindowsIdentity.GetCurrent();
        var security=new DirectorySecurity();security.SetAccessRuleProtection(true,false);
        security.AddAccessRule(new(user.User!,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }
    private static ProcessStartInfo PowerShell(string file,bool elevate)
    {
        var info=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),@"WindowsPowerShell\v1.0\powershell.exe"))
        {UseShellExecute=elevate,CreateNoWindow=!elevate,WindowStyle=ProcessWindowStyle.Hidden};
        if(elevate)info.Verb="runas";
        Add(info,"-NoLogo","-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",file);return info;
    }
    private static void Add(ProcessStartInfo info,params string[] args){foreach(string arg in args)info.ArgumentList.Add(arg);}
    private static async Task<JsonDocument?> ReadResultAsync(string path)
    {
        try{return File.Exists(path)?JsonDocument.Parse(await File.ReadAllTextAsync(path)):null;}
        catch(JsonException){return null;}catch(IOException){return null;}
    }
    private static void WriteRestoreLauncher(string state,string instance,string helper)
    {
        string Quote(string text)=>"'"+text.Replace("'","''")+"'";
        string script="$ErrorActionPreference='Stop'\r\n$state="+Quote(state)+"\r\n"+
            "Set-Content -LiteralPath (Join-Path $state 'restore.request') -Value 'manual_restore'\r\n"+
            "$command=\"& \"+"+Quote(Quote(helper))+"+\" -Operation Restore -InstanceId \"+"+Quote(Quote(instance))+"+\" -StateDirectory \"+"+Quote(Quote(state))+"\r\n"+
            "$encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))\r\n"+
            "Start-Process -FilePath 'powershell.exe' -Verb RunAs -WindowStyle Hidden -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-EncodedCommand',$encoded)\r\n";
        File.WriteAllText(Path.Combine(state,"Restore-Bluetooth.ps1"),script,new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(state,"Restore-Bluetooth.cmd"),"@echo off\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%~dp0Restore-Bluetooth.ps1\"\r\npause\r\n",Encoding.ASCII);
    }
}
