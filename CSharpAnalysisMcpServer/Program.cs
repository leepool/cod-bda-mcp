using System;
using System.IO;
using System.Linq;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Diagnostics.SymbolStore;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.FindSymbols;

[McpServerToolType]
public class CSharpAnalysisServer
{
    #region find_references_semantic (VS-style)

    private static MSBuildWorkspace? _ws;
    private static Compilation? _comp;
    private static string? _cachedProj;

    [McpServerTool(Name = "find_references_vs")]
    [Description("语义级查找所有引用，对齐 Visual Studio 查找结果。返回：读/写/调用标记、文件名、行号、项目名、整行文本。基于 MSBuildWorkspace + SymbolFinder，跨文件跨项目精确匹配。")]
    public async Task<string> FindReferencesVs(
        [Description("成员名（方法/属性/字段/事件）")] string memberName,
        [Description(".csproj 或 .sln 路径")] string projectPath,
        [Description("可选限定类名")] string? className = null,
        [Description("成员类型过滤 all/method/property/field/event，默认 all")] string memberType = "all",
        [Description("最多返回条数，默认 200")] int maxResults = 200)
    {
        try
        {
            if (_ws == null || _cachedProj != projectPath)
            {
                _ws?.CloseSolution();
                _ws = MSBuildWorkspace.Create();
                if (projectPath.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                {
                    var sol = await _ws.OpenSolutionAsync(projectPath);
                    _comp = await sol.Projects.First().GetCompilationAsync();
                }
                else
                {
                    var proj = await _ws.OpenProjectAsync(projectPath);
                    _comp = await proj.GetCompilationAsync();
                }
                _cachedProj = projectPath;
            }

            if (_comp == null) return "错误：编译失败";

            // 收集类型
            var types = _comp.GlobalNamespace.GetAllTypes();
            if (!string.IsNullOrEmpty(className))
                types = types.Where(t => t.Name.Equals(className, StringComparison.OrdinalIgnoreCase)
                                      || t.ToDisplayString().Contains(className)).ToList();

            var outLines = new List<string>();
            int count = 0;

            foreach (var t in types)
            {
                IEnumerable<ISymbol> members = t.GetMembers();
                if (!string.IsNullOrEmpty(memberName))
                    members = members.Where(m => m.Name.Equals(memberName, StringComparison.OrdinalIgnoreCase));

                members = memberType switch
                {
                    "method" => members.OfType<IMethodSymbol>(),
                    "property" => members.OfType<IPropertySymbol>(),
                    "field" => members.OfType<IFieldSymbol>(),
                    "event" => members.OfType<IEventSymbol>(),
                    _ => members
                };

                foreach (var sym in members)
                {
                    var refs = await SymbolFinder.FindReferencesAsync(sym, _ws.CurrentSolution);
                    foreach (var refGroup in refs)
                    {
                        foreach (var loc in refGroup.Locations)
                        {
                            if (count >= maxResults) goto done;

                            var doc = loc.Document;
                            if (!doc.FilePath?.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) == true) continue;

                            var lineSpan = loc.Location.GetLineSpan();
                            var lineNo = lineSpan.StartLinePosition.Line + 1;
                            var lineText = ReadLineSafe(doc.FilePath, lineNo);

                            // 读/写/调用 判定
                            var node = doc.GetSyntaxRootAsync().Result.FindNode(loc.Location.SourceSpan);
                            var access = ClassifyAccess(node);

                            outLines.Add($"[{access}] {Path.GetFileName(doc.FilePath)}:{lineNo} (Proj: {doc.Project.Name}) → {lineText.Trim()}");
                            count++;
                        }
                    }
                }
            }

        done:
            if (!outLines.Any()) return $"未找到 '{memberName}' 的引用";
            return $"引用 {count} 处：\n" + string.Join("\n", outLines);
        }
        catch (Exception ex)
        {
            return $"错误：{ex.Message}";
        }
    }

    private static string ClassifyAccess(SyntaxNode node)
    {
        if (node == null) return "read";

        // 写：赋值左值
        if (node.Parent is AssignmentExpressionSyntax assign && assign.Left == node)
            return "写";
        // 写：out/ref 参数
        if (node.Parent is ArgumentSyntax arg && (arg.RefOrOutKeyword.Kind() == SyntaxKind.OutKeyword || arg.RefOrOutKeyword.Kind() == SyntaxKind.RefKeyword))
            return "写";
        // 调用
        if (node.Parent is InvocationExpressionSyntax inv && inv.Expression == node)
            return "call";
        if (node.Parent is MemberAccessExpressionSyntax ma && ma.Name == node &&
            ma.Parent is InvocationExpressionSyntax)
            return "call";

        return "读";
    }

    private static string ReadLineSafe(string filePath, int lineNo)
    {
        try
        {
            var lines = File.ReadAllLines(filePath);
            if (lineNo >= 1 && lineNo <= lines.Length)
                return lines[lineNo - 1];
        }
        catch { }
        return "";
    }

    #endregion
}

// 扩展：递归拿所有类型
public static class SymbolExtensions
{
    public static IEnumerable<INamedTypeSymbol> GetAllTypes(this INamespaceSymbol ns)
    {
        foreach (var type in ns.GetTypeMembers())
        {
            yield return type;
            foreach (var nested in type.GetTypeMembers())
                yield return nested;
        }
        foreach (var child in ns.GetNamespaceMembers())
            foreach (var t in child.GetAllTypes())
                yield return t;
    }
}


class Program
{
    static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<CSharpAnalysisServer>();

        await builder.Build().RunAsync();
    }
}
