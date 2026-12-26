using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using INotify = System.ComponentModel.INotifyPropertyChanged;
using CommunityToolkit.Mvvm.Input;
using FluentAssertions;
using Winhance.WPF.Features.FileManager.Agent;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.Tests.Agent.Attack;

/// <summary>
/// Presses every button of every page of the Projects tab, and opens each page, while every service it uses fails and
/// Winhance's data folder cannot be written. The page has to say so: an error that leaves the command ends in the app's
/// handler for errors nobody expected.
/// </summary>
public sealed class AttackCPageTests
{
    private const string Open = "(open)";

    public static TheoryData<Type> Pages() => new(
        typeof(AgentAccessViewModel), typeof(AssistantsViewModel), typeof(BoardViewModel), typeof(EvidenceViewModel), typeof(PathsViewModel), typeof(ProjectsViewModel),
        typeof(RepairsViewModel), typeof(StorageViewModel), typeof(ToolchainPageModel), typeof(DriveCareViewModel), typeof(AtlasLibraryViewModel));

    [Theory]
    [MemberData(nameof(Pages))]
    public void No_Button_Lets_An_Error_Of_A_File_Or_Drive_Reach_The_App(Type page)
    {
        var (escaped, pressed) = (new SortedSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        for (var seed = 0; seed < 4; seed++)
        {
            foreach (var button in Buttons(page).Select(b => b.Name).Append(Open))
            {
                foreach (var error in Press(page, button, seed, pressed))
                {
                    escaped.Add($"{button}: {error.GetType().Name} {error.Message} {error.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains(page.Name, StringComparison.Ordinal))?.Trim()}");
                }
            }
        }

        escaped.Should().BeEmpty();
        pressed.Should().HaveCountGreaterThan(1, "otherwise nothing was tried");
    }

    private static IEnumerable<PropertyInfo> Buttons(Type page) =>
        page.GetProperties().Where(p => typeof(ICommand).IsAssignableFrom(p.PropertyType) && !p.Name.EndsWith("CancelCommand", StringComparison.Ordinal));

    /// <summary>Opens a page that works, breaks everything and presses one button; the errors that got out.</summary>
    private static List<Exception> Press(Type page, string button, int seed, HashSet<string> pressed)
    {
        var root = Path.Combine(Path.GetTempPath(), "winhance-pages-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            return PageThread.Run(async () =>
            {
                Exception? error = null;
                var model = Make(page, new Sample(seed, root), () => error)!;
                Answer(model, root);
                await OpenAsync(model);
                foreach (var text in page.GetProperties().Where(p => p.PropertyType == typeof(string) && p.SetMethod is { IsPublic: true } && string.IsNullOrEmpty((string?)p.GetValue(model))))
                {
                    text.SetValue(model, root);
                }

                error = seed % 2 == 0 ? new IOException("The disk is full.") : new UnauthorizedAccessException("Access is denied.");
                Directory.Delete(root, recursive: true);
                await File.WriteAllTextAsync(root, "in the way of the data folder");
                if (button == Open)
                {
                    pressed.Add(button);
                    await OpenAsync(model);
                    return;
                }

                var command = (IRelayCommand)page.GetProperty(button)!.GetValue(model)!;
                foreach (var row in Rows(model, command, root).Where(command.CanExecute))
                {
                    pressed.Add(button);
                    if (command is not IAsyncRelayCommand slow)
                    {
                        command.Execute(row);
                        continue;
                    }

                    var run = slow.ExecuteAsync(row);
                    if (await Task.WhenAny(run, Task.Delay(300)) != run)
                    {
                        slow.Cancel(); // it waits for something: a file that becomes free, a drive that is plugged in
                    }
                    else
                    {
                        await run;
                    }
                }
            });
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            File.Delete(root);
        }
    }

    private static Task OpenAsync(object model) =>
        new[] { "RefreshCommand", "LoadCommand", "LookCommand" }.Select(n => model.GetType().GetProperty(n)?.GetValue(model)).OfType<IAsyncRelayCommand>().FirstOrDefault() is { } load ? load.ExecuteAsync(null)
        : new[] { "ShowAsync", "RefreshAsync" }.Select(n => model.GetType().GetMethod(n, Type.EmptyTypes)).OfType<MethodInfo>().FirstOrDefault() is { } show ? (Task)show.Invoke(model, null)!
        : Task.CompletedTask;

    /// <summary>What the user would choose in a dialog.</summary>
    private static void Answer(object model, string root)
    {
        foreach (var p in model.GetType().GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(p => p.SetMethod != null))
        {
            object? answer = p.PropertyType == typeof(Func<string?>) ? () => root
                : p.PropertyType == typeof(Func<string, string?>) ? (string _) => root
                : p.PropertyType == typeof(Func<string, string, string?>) ? (string _, string _) => root
                : p.PropertyType == typeof(Func<string, bool>) ? (string _) => true
                : p.PropertyType == typeof(Action<string>) ? (string _) => { }
                : p.PropertyType == typeof(Action<Action>) ? (Action a) => a()
                : null;
            if (answer != null)
            {
                p.SetValue(model, answer is Delegate d ? Delegate.CreateDelegate(p.PropertyType, d.Target, d.Method) : answer);
            }
        }
    }

    /// <summary>The rows a button can be pressed on.</summary>
    private static IReadOnlyList<object?> Rows(object model, IRelayCommand command, string root)
    {
        var wanted = command.GetType().GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRelayCommand<>))?.GetGenericArguments()[0];
        return wanted == null ? new object?[] { null } : wanted == typeof(string) ? new object?[] { root } : Inside(model, wanted, 0).Take(2).ToList();
    }

    private static IEnumerable<object> Inside(object at, Type wanted, int depth)
    {
        foreach (var value in depth > 3 ? Enumerable.Empty<object?>() : at.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0 && (typeof(INotify).IsAssignableFrom(p.PropertyType) || typeof(IEnumerable).IsAssignableFrom(p.PropertyType)) && p.PropertyType != typeof(string)).Select(p => p.GetValue(at)))
        {
            foreach (var item in value is IEnumerable many ? many.Cast<object?>().Take(5).OfType<object>().ToList() : value == null ? new List<object>() : new List<object> { value })
            {
                if (wanted.IsInstanceOfType(item))
                {
                    yield return item;
                }
                else if (item is INotify)
                {
                    foreach (var deeper in Inside(item, wanted, depth + 1))
                    {
                        yield return deeper;
                    }
                }
            }
        }
    }

    /// <summary>Makes a page's model: its services answer with samples until there is an error to throw.</summary>
    private static object? Make(Type type, Sample sample, Func<Exception?> error, string name = "")
    {
        if (type.IsInterface)
        {
            return type.IsGenericType ? sample.Of(type, name) : Shaky.For(type, sample, error);
        }

        if (type == typeof(string))
        {
            return name.Contains("older", StringComparison.Ordinal) ? Path.Combine(sample.Root, name) : null; // its data folder
        }

        if (typeof(Delegate).IsAssignableFrom(type) || type.IsValueType)
        {
            return null;
        }

        var ctor = type.GetConstructors().MaxBy(c => c.GetParameters().Length)!;
        return ctor.Invoke(ctor.GetParameters().Select(p => Make(p.ParameterType, sample, error, p.Name!) ?? (p.HasDefaultValue ? p.DefaultValue : null)).ToArray());
    }

    /// <summary>Makes a plausible value of any type of the contracts; another seed gives other states.</summary>
    private sealed class Sample(int seed, string root)
    {
        public string Root { get; } = root;

        public object? Of(Type type, string name, int depth = 0)
        {
            if (type == typeof(string))
            {
                return name.EndsWith("Root", StringComparison.Ordinal) ? Path.GetPathRoot(Root) : name.Contains("Path", StringComparison.Ordinal) || name.Contains("Folder", StringComparison.Ordinal) ? Path.Combine(Root, "x") : "word";
            }

            if (Nullable.GetUnderlyingType(type) is { } inner)
            {
                return Of(inner, name, depth);
            }

            if (type.IsEnum)
            {
                var values = Enum.GetValues(type);
                return values.GetValue((seed + name.Length) % values.Length);
            }

            if (type.IsPrimitive)
            {
                return type == typeof(bool) ? (seed + name.Length) % 2 == 0 : type == typeof(char) ? 'Q' : Convert.ChangeType(1, type, System.Globalization.CultureInfo.InvariantCulture);
            }

            if (type == typeof(DateTime) || type == typeof(TimeSpan) || type == typeof(CancellationToken))
            {
                return type == typeof(DateTime) ? new DateTime(2026, 12, 26, 1, 2, 3, DateTimeKind.Utc) : Activator.CreateInstance(type);
            }

            if (type == typeof(Task) || depth > 8 || typeof(Delegate).IsAssignableFrom(type))
            {
                return type == typeof(Task) ? Task.CompletedTask : null;
            }

            return type.IsGenericType ? Generic(type, name, depth) : type.IsAbstract ? null : Record(type, depth);
        }

        private object? Generic(Type type, string name, int depth)
        {
            var (open, of) = (type.GetGenericTypeDefinition(), type.GetGenericArguments());
            if (open == typeof(Task<>))
            {
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(of).Invoke(null, new[] { Of(of[0], name, depth + 1) });
            }

            if (of.Length == 2 && type.IsAssignableFrom(typeof(Dictionary<,>).MakeGenericType(of)))
            {
                var map = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(of))!;
                if (Of(of[1], name, depth + 1) is { } value)
                {
                    map[Of(of[0], "Id", depth + 1)!] = value;
                }

                return map;
            }

            if (of.Length == 1 && type.IsAssignableFrom(typeof(List<>).MakeGenericType(of)))
            {
                var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(of))!;
                if (Of(of[0], name.TrimEnd('s'), depth + 1) is { } item)
                {
                    list.Add(item);
                }

                return list;
            }

            return type.IsAbstract ? null : Activator.CreateInstance(type, of.Select(a => Of(a, name, depth + 1)).ToArray());
        }

        private object? Record(Type type, int depth)
        {
            var parameters = type.GetConstructors().Select(c => c.GetParameters()).Where(p => p is not [{ } only] || only.ParameterType != type).MaxBy(p => p.Length) ?? Array.Empty<ParameterInfo>();
            var made = Activator.CreateInstance(type, parameters.Select(p => Of(p.ParameterType, p.Name!, depth + 1)).ToArray());
            foreach (var p in type.GetProperties().Where(p => p.SetMethod is { IsPublic: true } && parameters.All(a => a.Name != p.Name)))
            {
                p.SetValue(made, Of(p.PropertyType, p.Name, depth + 1) ?? p.GetValue(made));
            }

            return made;
        }
    }

    /// <summary>The page's own thread: what is awaited comes back to it, and an error nobody waited for ends here.</summary>
    private sealed class PageThread : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Call, object? State)> _queue = new();

        public static List<Exception> Run(Func<Task> work)
        {
            var errors = new List<Exception>();
            var page = new PageThread();
            var thread = new Thread(() =>
            {
                SetSynchronizationContext(page);
                work().ContinueWith(
                    done =>
                    {
                        if (done.Exception is { } failed)
                        {
                            errors.Add(failed.InnerException!);
                        }

                        page._queue.CompleteAdding();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.FromCurrentSynchronizationContext());
                foreach (var (call, state) in page._queue.GetConsumingEnumerable())
                {
                    try
                    {
                        call(state);
                    }
                    catch (Exception ex)
                    {
                        errors.Add(ex);
                    }
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return errors;
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!_queue.IsAddingCompleted)
            {
                _queue.Add((d, state));
            }
        }
    }
}

/// <summary>A service whose every call answers with a sample, or fails once there is an error.</summary>
public class Shaky : DispatchProxy
{
    private static readonly ConditionalWeakTable<object, Tuple<Func<Type, string, object?>, Func<Exception?>>> Behaviour = new();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var (answer, error) = Behaviour.TryGetValue(this, out var known) ? known : throw new InvalidOperationException();
        var returns = targetMethod!.ReturnType;
        if (targetMethod.IsSpecialName && returns == typeof(void))
        {
            return null; // someone listens to an event
        }

        if (error() is not { } failure)
        {
            return returns == typeof(void) ? null : answer(returns, targetMethod.Name);
        }

        return returns == typeof(Task) ? Task.FromException(failure)
            : returns.IsGenericType && returns.GetGenericTypeDefinition() == typeof(Task<>)
                ? typeof(Task).GetMethods().Single(m => m.Name == nameof(Task.FromException) && m.IsGenericMethod).MakeGenericMethod(returns.GetGenericArguments()).Invoke(null, new object[] { failure })
                : throw failure;
    }

    internal static object For(Type service, object sample, Func<Exception?> error)
    {
        var made = typeof(DispatchProxy).GetMethods().Single(m => m.Name == nameof(Create) && m.IsGenericMethodDefinition).MakeGenericMethod(service, typeof(Shaky)).Invoke(null, null)!;
        var of = sample.GetType().GetMethod("Of")!;
        Behaviour.Add(made, Tuple.Create<Func<Type, string, object?>, Func<Exception?>>((type, name) => of.Invoke(sample, new object[] { type, name, 0 }), error));
        return made;
    }
}
