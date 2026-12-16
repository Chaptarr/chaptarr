using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace Chaptarr.Core.Test.Common
{
    [TestFixture]
    public class TestTimingPolicyFixture
    {
        [Test]
        public void test_outcomes_must_not_depend_on_execution_speed()
        {
            var started = Stopwatch.GetTimestamp();
            var root = Path.Combine(RepositorySource.FindRoot(), "src", "Chaptarr.Core.Test");
            var files = 0;
            var failures = new List<string>();
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var path = Path.GetRelativePath(root, file);
                if (path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "TestResults")) continue;
                files++;
                failures.AddRange(Violations(File.ReadAllText(file)).Select(issue => $"{path}:{issue}"));
            }
            TestContext.Out.WriteLine($"Checked {files} source files in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
            Assert.That(files, Is.Positive);
            Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
        }

        [TestCase("[Timeout(1000)] void Check() {}", 1)]
        [TestCase("[NUnit.Framework.MaxTimeAttribute(1000), CancelAfter(1000)] void Check() {}", 2)]
        [TestCase("void Check() { double Measure() { var watch = Stopwatch.StartNew(); return watch.Elapsed.TotalMilliseconds; } var ratio = Measure() / Measure(); Assert.That(ratio, Is.LessThan(8)); }", 1)]
        [TestCase("void Check() { var samples = new List<long>(); samples.Add(Environment.TickCount64); Assert.That(samples.Max(), Is.LessThan(8)); }", 1)]
        [TestCase("void Check() { var start = Stopwatch.GetTimestamp(); Assert.That(start, Is.Positive); }", 1)]
        [TestCase("void Check() { var elapsed = Stopwatch.GetElapsedTime(start); TestContext.Out.WriteLine(elapsed); Assert.That(result, Is.True, $\"took {elapsed}\"); }", 0)]
        [TestCase("void Check() { Assert.That(result, $\"took {watch.Elapsed}\"); }", 0)]
        [TestCase("void Check() { Assert.Multiple(() => { TestContext.Out.WriteLine(watch.Elapsed); Assert.That(result, Is.True); }); }", 0)]
        [TestCase("void Check() { samples.Add(watch.Elapsed); TestContext.Out.WriteLine(samples); Assert.That(samples.Count, Is.EqualTo(4)); }", 0)]
        [TestCase("void Check() { Assert.That(nextRetry, Is.InRange(DateTime.UtcNow, DateTime.UtcNow.AddMinutes(10))); }", 0)]
        public void guard_recognizes_speed_assertions_without_banning_diagnostics(string member, int expected)
        {
            Assert.That(Violations($"class Example {{ {member} }}"), Has.Count.EqualTo(expected));
        }

        private static List<string> Violations(string source)
        {
            var tree = CSharpSyntaxTree.ParseText(source);
            var root = tree.GetRoot();
            var failures = new List<string>();
            void Report(SyntaxNode node, string message) =>
                failures.Add($"{tree.GetLineSpan(node.Span).StartLinePosition.Line + 1}: {message}");

            foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
            {
                var name = attribute.Name.GetLastToken().ValueText;
                if (name is "Timeout" or "MaxTime" or "CancelAfter" or "TimeoutAttribute" or "MaxTimeAttribute" or "CancelAfterAttribute")
                    Report(attribute, $"[{name}] makes CI depend on runner speed. Use an outcome check with a bounded wait for its signal.");
            }

            // Method-local data flow only. Propagate each edge once; diagnostics and
            // collection sizes aren't assertions about the values of their samples.
            foreach (var method in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
            {
                var nodes = method.DescendantNodes().ToArray();
                if (!nodes.Any(IsClock)) continue;
                var tainted = new HashSet<string>(StringComparer.Ordinal);
                var pending = new Queue<string>();
                var consumers = new Dictionary<string, List<string>>(StringComparer.Ordinal);

                void Mark(string name)
                {
                    if (tainted.Add(name)) pending.Enqueue(name);
                }

                void Connect(string target, ExpressionSyntax expression)
                {
                    foreach (var part in ValueNodes(expression))
                    {
                        if (IsClock(part)) Mark(target);
                        if (part is not IdentifierNameSyntax id) continue;
                        if (!consumers.TryGetValue(id.Identifier.ValueText, out var names))
                            consumers[id.Identifier.ValueText] = names = new List<string>();
                        names.Add(target);
                    }
                }

                foreach (var node in nodes)
                {
                    switch (node)
                    {
                        case VariableDeclaratorSyntax { Initializer: { } init } variable:
                            Connect(variable.Identifier.ValueText, init.Value);
                            break;
                        case AssignmentExpressionSyntax { Left: IdentifierNameSyntax left } assignment:
                            Connect(left.Identifier.ValueText, assignment.Right);
                            break;
                        case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax collection } add } call
                            when add.Name.Identifier.ValueText == "Add":
                            foreach (var arg in call.ArgumentList.Arguments) Connect(collection.Identifier.ValueText, arg.Expression);
                            break;
                        case LocalFunctionStatementSyntax { ExpressionBody: { } body } local:
                            Connect(local.Identifier.ValueText, body.Expression);
                            break;
                        case ReturnStatementSyntax { Expression: { } result } returned:
                            var function = returned.Ancestors().FirstOrDefault(parent => parent is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax);
                            if (function is LocalFunctionStatementSyntax localFunction) Connect(localFunction.Identifier.ValueText, result);
                            break;
                    }
                }

                while (pending.TryDequeue(out var sourceName))
                {
                    if (consumers.TryGetValue(sourceName, out var names))
                        foreach (var name in names) Mark(name);
                }

                foreach (var call in nodes.OfType<InvocationExpressionSyntax>())
                {
                    if (call.Expression is not MemberAccessExpressionSyntax member) continue;
                    var owner = member.Expression.GetFirstToken().ValueText;
                    if (owner is not ("Assert" or "Is" or "Has" or "Does")) continue;
                    // The nested outcome assertions are visited individually.
                    if (owner == "Assert" && member.Name.Identifier.ValueText is "Multiple" or "MultipleAsync") continue;
                    var arguments = call.ArgumentList.Arguments.Where(arg => arg.NameColon?.Name.Identifier.ValueText != "message");
                    if (owner == "Assert")
                    {
                        arguments = arguments.Take(member.Name.Identifier.ValueText is "True" or "False" or "IsTrue" or "IsFalse" ? 1 : 2);
                        if (member.Name.Identifier.ValueText == "That")
                            arguments = arguments.Where((arg, index) => index == 0 || arg.Expression is not InterpolatedStringExpressionSyntax);
                    }
                    if (arguments.SelectMany(arg => ValueNodes(arg.Expression)).Any(part =>
                        IsClock(part) || part is IdentifierNameSyntax id && tainted.Contains(id.Identifier.ValueText)))
                        Report(call, "Do not assert elapsed time or stopwatch-derived values. Assert the behavior instead.");
                }
            }

            return failures;
        }

        private static IEnumerable<SyntaxNode> ValueNodes(ExpressionSyntax expression) =>
            expression.DescendantNodesAndSelf(node => node is not MemberAccessExpressionSyntax member ||
                member.Name.Identifier.ValueText is not ("Count" or "Length"));

        private static bool IsClock(SyntaxNode node) => node is MemberAccessExpressionSyntax member &&
            (member.Name.Identifier.ValueText.StartsWith("Elapsed", StringComparison.Ordinal) ||
             member.Name.Identifier.ValueText is "GetElapsedTime" or "GetTimestamp" or "TickCount" or "TickCount64");
    }
}
