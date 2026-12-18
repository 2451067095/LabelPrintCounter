using System.Reflection;
using System.Text;

namespace LabelPrintCounter.TestRunner;

/// <summary>
/// 不依赖 vstest/testhost 的轻量测试执行器：反射执行测试程序集中的 [Fact] 方法。
/// 某些受限 Windows 环境无法让 testhost 打开父进程句柄，导致 `dotnet test` 启动失败，
/// 此时可用 `dotnet run --project tests/LabelPrintCounter.TestRunner` 运行同一批测试。
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var filter = args.FirstOrDefault(arg => !arg.StartsWith("--", StringComparison.Ordinal));
        var testAssembly = Assembly.Load("LabelPrintCounter.Tests");
        var testTypes = testAssembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && type.GetConstructor(Type.EmptyTypes) is not null)
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .ToList();

        var passed = 0;
        var failed = 0;
        var skipped = 0;
        var failures = new List<(string Name, string Error)>();

        foreach (var type in testTypes)
        {
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(IsFact)
                .OrderBy(method => method.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var method in methods)
            {
                var name = $"{type.Name}.{method.Name}";
                if (!string.IsNullOrWhiteSpace(filter) &&
                    !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var skip = GetSkipReason(method);
                if (!string.IsNullOrWhiteSpace(skip))
                {
                    skipped++;
                    Console.WriteLine($"SKIP {name}: {skip}");
                    continue;
                }

                object? instance = null;
                try
                {
                    instance = Activator.CreateInstance(type);
                    var result = method.Invoke(instance, null);
                    if (result is Task task)
                    {
                        await task.ConfigureAwait(false);
                    }
                    else if (result is ValueTask valueTask)
                    {
                        await valueTask.ConfigureAwait(false);
                    }

                    passed++;
                    Console.WriteLine($"PASS {name}");
                }
                catch (Exception ex)
                {
                    var actual = ex is TargetInvocationException { InnerException: not null } tie
                        ? tie.InnerException!
                        : ex;
                    failed++;
                    failures.Add((name, actual.ToString()));
                    Console.WriteLine($"FAIL {name}: {actual.Message}");
                }
                finally
                {
                    if (instance is IAsyncDisposable asyncDisposable)
                    {
                        try
                        {
                            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                    else if (instance is IDisposable disposable)
                    {
                        try
                        {
                            disposable.Dispose();
                        }
                        catch
                        {
                        }
                    }
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Total: {passed + failed + skipped}, Passed: {passed}, Failed: {failed}, Skipped: {skipped}");
        if (failures.Count > 0)
        {
            Console.WriteLine();
            foreach (var (name, error) in failures)
            {
                Console.WriteLine(new string('=', 80));
                Console.WriteLine("FAILED: " + name);
                Console.WriteLine(error);
            }
        }

        return failed == 0 ? 0 : 1;
    }

    private static bool IsFact(MethodInfo method)
    {
        return method.GetCustomAttributes(inherit: false)
            .Any(attribute => attribute.GetType().FullName == "Xunit.FactAttribute");
    }

    private static string? GetSkipReason(MethodInfo method)
    {
        var attribute = method.GetCustomAttributes(inherit: false)
            .FirstOrDefault(a => a.GetType().FullName == "Xunit.FactAttribute");
        var skipProperty = attribute?.GetType().GetProperty("Skip");
        return skipProperty?.GetValue(attribute) as string;
    }
}
