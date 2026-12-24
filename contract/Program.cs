// App of the contract test (tests/contract in aivory-monitor).
using AIVory.Monitor;

var agent = AIVoryMonitorAgent.Init();
Thread.Sleep(1500);
PlaceA();
PlaceB();
throw new ApplicationException("contract-crash");

void PlaceA()
{
    try
    {
        throw new ArgumentException("contract-a");
    }
    catch (ArgumentException e)
    {
        var password = Environment.GetEnvironmentVariable("CONTRACT_SECRET");
        agent.CaptureException(e, new Dictionary<string, object?> { ["password"] = password });
    }
}

void PlaceB()
{
    try
    {
        throw new ArgumentException("contract-b");
    }
    catch (ArgumentException e)
    {
        agent.CaptureException(e);
    }
}
