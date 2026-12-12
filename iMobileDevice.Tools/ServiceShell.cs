using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Services;

namespace iMobileDevice.Tools;

public sealed class Session<T>(T service, CancellationToken token)
{
    public T Service { get; } = service;
    public CancellationToken Token { get; } = token;
}

internal static class ServiceShell
{
    internal static async Task RunAsync<T>(T service, CancellationToken token)
    {
        var globals = new Session<T>(service, token);
        var options = ScriptOptions.Default.AddReferences(typeof(T).Assembly, typeof(Session<>).Assembly,
            typeof(PlistNode).Assembly, typeof(Enumerable).Assembly)
            .AddImports("System", "System.IO", "System.Linq", "System.Collections.Generic",
                typeof(PlistNode).Namespace!, typeof(DtxConnection).Namespace!, typeof(PlistServiceWire).Namespace!);
        var state = await CSharpScript.RunAsync("", options, globals, typeof(Session<T>), token);
        Console.Error.WriteLine($"C# session for {typeof(T).Name}. Use Service and Token. Enter exit to close.");
        while (true)
        {
            if (!Console.IsInputRedirected) Console.Error.Write("> ");
            string? line = await Console.In.ReadLineAsync(token);
            if (line is null or "exit" or "quit") break;
            try
            {
                var parse = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(kind: Microsoft.CodeAnalysis.SourceCodeKind.Script);
                while (!Microsoft.CodeAnalysis.CSharp.SyntaxFactory.IsCompleteSubmission(
                    Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(line, parse, cancellationToken: token)))
                {
                    if (!Console.IsInputRedirected) Console.Error.Write(". ");
                    string? next = await Console.In.ReadLineAsync(token);
                    if (next == null) break;
                    line += Environment.NewLine + next;
                }
                state = await state.ContinueWithAsync(line, options, cancellationToken: token);
                if (state.ReturnValue is { } value)
                    Console.WriteLine(value switch
                    {
                        PlistNode node => System.Text.Encoding.UTF8.GetString(PlistSerializer.WriteXml(node)),
                        System.Text.Json.Nodes.JsonNode json => json.ToJsonString(),
                        _ => Microsoft.CodeAnalysis.CSharp.Scripting.Hosting.CSharpObjectFormatter.Instance.FormatObject(value)
                    });
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { Console.Error.WriteLine(ex.Message); }
        }
    }
}
