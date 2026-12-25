using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using OpenClaw.Core.Models;
using OpenClaw.Diagnosis;

try
{
    // Check the parent, sealed-results and oracle canaries before reading any observations.
    if (args.Length != 3 || Environment.GetEnvironmentVariable("OPENCLAW_EVALUATOR_CANARY") is not null)
        return 2;
    foreach (var path in args)
    {
        try
        {
            using var marker = File.OpenRead(path);
            return 2;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException) { }
    }
    try
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(IPAddress.Parse("192.0.2.1"), 9);
        return 2;
    }
    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AccessDenied or SocketError.NetworkUnreachable) { }

    var input = await JsonSerializer.DeserializeAsync(Console.OpenStandardInput(), DiagnosisJson.Default.DiagnosisInput);
    if (input is null)
        return 2;
    var diagnosis = HarnessDiagnosis.Analyze(input);
    Console.WriteLine(diagnosis is null ? "null" :
        JsonSerializer.Serialize(diagnosis.Candidate, CoreJsonContext.Default.HarnessCandidateRequest));
    return 0;
}
catch (Exception)
{
    return 1;
}
