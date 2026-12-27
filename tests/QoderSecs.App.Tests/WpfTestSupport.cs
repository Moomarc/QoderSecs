using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using QoderSecs.App.ViewModels;
using QoderSecs.Core.Connection;
using QoderSecs.Core.Messages;
using QoderSecs.Core.Profiles;

namespace QoderSecs.App.Tests;

internal static class WpfTestSupport
{
    public const string SnapshotDirectoryVariable = "QODERSECS_UI_SNAPSHOT_DIR";

    private static readonly Lazy<Dispatcher> StaDispatcher =
        new(CreateStaDispatcher, LazyThreadSafetyMode.ExecutionAndPublication);
    private static HwndSource? _inputSource;

    public static void RunOnSta(Action action)
    {
        var dispatcher = StaDispatcher.Value;
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Invoke(action);
    }

    public static MainViewModel CreateOwner()
    {
        var settings = new ConnectionSettingsStore(
            Path.Combine(AppContext.BaseDirectory, $"unused-ui-{Guid.NewGuid():N}.json"));
        var owner = new MainViewModel(settings);
        owner.InitializeAsync().GetAwaiter().GetResult();
        return owner;
    }

    public static MessageEntry Entry(string? itemType = "A")
    {
        var structure = new XElement("Structure");
        if (itemType is not null)
        {
            structure.Add(new XElement(itemType, new XElement("Value", "x")));
        }

        var message = new XElement(
            "Message",
            new XAttribute("Name", "M"),
            new XAttribute("Description", "Visual test"),
            new XElement("Stream", 6),
            new XElement("Function", 11),
            structure);
        _ = new XElement("SXML", new XElement("MessageDictionary", message));
        return new MessageEntry(message, "M", "Visual test", 6, 11, false, null, structure, 0);
    }

    public static CommunicationRecord Record(int stream = 6, int function = 11) =>
        new(
            SecsDirection.Out,
            0x1020304,
            new SecsHeader(stream, function, false),
            new DateTimeOffset(2026, 12, 27, 17, 0, 0, TimeSpan.FromHours(8)),
            $"<S{stream}F{function}\n  <A 'x'>\n>.",
            RecordStatus.Sent);

    public static MainWindow CreateWindow(MainViewModel owner)
    {
        var window = new MainWindow { DataContext = owner };
        return window;
    }

    public static FrameworkElement Layout(MainWindow window, double width, double height)
    {
        // 不 Show 真实窗口；只布局其内容根，绑定仍从 Window.DataContext 继承。
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(
            DispatcherPriority.Background,
            new Action(() => { }));
        return root;
    }

    public static RenderTargetBitmap Render(FrameworkElement root, int width, int height, string fileName)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        bitmap.Freeze();
        var directory = Environment.GetEnvironmentVariable(SnapshotDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, fileName);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }

        return bitmap;
    }

    public static KeyEventArgs Key(Key key)
    {
        EnsureInputSource();
        return new KeyEventArgs(Keyboard.PrimaryDevice, _inputSource, 0, key)
        {
            RoutedEvent = Keyboard.KeyDownEvent
        };
    }

    public static DragEventArgs Drag(IDataObject data, UIElement target)
    {
        // WPF 只在内部创建 DragEventArgs；测试通过同一运行时构造函数构造事件参数。
        var args = (DragEventArgs)Activator.CreateInstance(
            typeof(DragEventArgs),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [data, DragDropKeyStates.None, DragDropEffects.Copy, target, new Point(0, 0)],
            culture: null)!;
        args.RoutedEvent = DragDrop.DragOverEvent;
        return args;
    }

    public static void Invoke(object target, string methodName, params object?[] arguments)
    {
        var method = target.GetType().GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(target.GetType().FullName, methodName);
        InvokeMethod(method, target, arguments);
    }

    public static T InvokeStatic<T>(Type type, string methodName, params object?[] arguments)
    {
        var method = type.GetMethod(
            methodName,
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(type.FullName, methodName);
        return (T)InvokeMethod(method, null, arguments)!;
    }

    public static void AssertWithin(FrameworkElement container, FrameworkElement element)
    {
        Assert.IsGreaterThan(0.0, element.ActualWidth, $"{element.Name} 没有布局宽度");
        Assert.IsGreaterThan(0.0, element.ActualHeight, $"{element.Name} 没有布局高度");
        var topLeft = element.TransformToAncestor(container).Transform(new Point(0, 0));
        var bottomRight = element.TransformToAncestor(container).Transform(
            new Point(element.ActualWidth, element.ActualHeight));
        Assert.IsGreaterThanOrEqualTo(-1.0, topLeft.X, $"{element.Name} 左缘越界");
        Assert.IsGreaterThanOrEqualTo(-1.0, topLeft.Y, $"{element.Name} 上缘越界");
        Assert.IsLessThanOrEqualTo(container.ActualWidth + 1.0, bottomRight.X, $"{element.Name} 右缘越界");
        Assert.IsLessThanOrEqualTo(container.ActualHeight + 1.0, bottomRight.Y, $"{element.Name} 下缘越界");
    }

    private static object? InvokeMethod(MethodInfo method, object? target, object?[] arguments)
    {
        try
        {
            return method.Invoke(target, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private static void EnsureInputSource()
    {
        _inputSource ??= new HwndSource(new HwndSourceParameters("QoderSecsOffscreenInput")
        {
            Width = 1,
            Height = 1
        });
    }

    private static Dispatcher CreateStaDispatcher()
    {
        using var ready = new ManualResetEventSlim();
        Dispatcher? dispatcher = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                EnsureApplication();
                dispatcher = Dispatcher.CurrentDispatcher;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                ready.Set();
            }

            if (failure is null)
            {
                Dispatcher.Run();
            }
        })
        {
            IsBackground = true,
            Name = "QoderSecs shared WPF test dispatcher"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!ready.Wait(60_000))
        {
            throw new TimeoutException("WPF 测试调度线程启动超时");
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return dispatcher ?? throw new InvalidOperationException("WPF 测试调度线程未返回 Dispatcher");
    }

    private static void EnsureApplication()
    {
        if (Application.Current is not null)
        {
            return;
        }

        var app = new QoderSecs.App.App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }
}
