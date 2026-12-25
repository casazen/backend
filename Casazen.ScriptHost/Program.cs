using Casazen.ScriptHost;
using Microsoft.Win32.SafeHandles;

// Console opens the terminal at its first use, which the sandbox refuses: the two pipes are used directly.
var parent = new ParentChannel(
    new FileStream(new SafeFileHandle(0, false), FileAccess.Read, 0),
    new FileStream(new SafeFileHandle(1, false), FileAccess.Write, 0));
if (parent.ReadJob() is not { } job)
    return 2;

ScriptEngine engine;
try
{
    RuntimeWarmUp.LoadEverything();
    engine = new ScriptEngine(job, parent);
    engine.WarmUp();
    ProcessSandbox.Enter(job);
}
catch (Exception)
{
    parent.WriteRefused();
    return 3;
}

parent.WriteReady();

var script = new Thread(() => parent.WriteDone(engine.Run()), ScriptEngine.StackBytes) { IsBackground = true };
script.Start();

// The end of the input means that the application is gone or has given up: nothing may keep running without it.
parent.ForwardRepliesUntilClosed();
return 0;
