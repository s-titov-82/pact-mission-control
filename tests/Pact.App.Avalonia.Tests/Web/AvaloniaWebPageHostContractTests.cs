using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Pact.App.Avalonia.Lifecycle;
using Pact.App.Avalonia.Tests.Fakes;
using Pact.App.Avalonia.Web;
using Pact.Core.Presentation;
using Pact.Core.Web.Monitoring;

namespace Pact.App.Avalonia.Tests.Web;

public sealed class AvaloniaWebPageHostContractTests
{
	[AvaloniaTest]
	public async Task Http_error_shows_status_body_and_retry_instead_of_a_blank_native_view()
	{
		await AssertErrorSurfaceAsync(null);
		await AssertErrorSurfaceAsync("Access denied");
		await AssertErrorSurfaceAsync("{\n  \"error\": \"forbidden\"\n}");
	}

	private static async Task AssertErrorSurfaceAsync(string? body)
	{
		ObservedTaskGroup tasks = new(static (_, _) => Task.CompletedTask);
		Grid container = new();
		NativeWebView view = new();
		container.Children.Add(view);
		AvaloniaWebPageHost host = new("page", view, container,
			eventTasks: tasks, scriptInvoker: (_, _) => Task.FromResult<string?>(
				System.Text.Json.JsonSerializer.Serialize(new { status = 503, hasContent = false, body })));
		string? failure = null;
		host.NavigationFailed += (_, value) => failure = value;
		host.GetType().GetMethod("OnNavigationCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, [null, new WebViewNavigationCompletedEventArgs
			{
				Request = new Uri("https://example.test/unavailable"), IsSuccess = false
			}]);
		await Dispatcher.UIThread.InvokeAsync(static () => { });
		await tasks.CompleteAndDrainAsync();
		failure.ShouldNotBeNull().ShouldContain("503");
		view.IsVisible.ShouldBeFalse();
		var message = container.Children.OfType<Border>().Single();
		message.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text)
			.ShouldContain(text => text != null && text.Contains("503", StringComparison.Ordinal));
		message.GetVisualDescendants().OfType<Button>().ShouldHaveSingleItem();
		message.GetVisualDescendants().OfType<Image>().Single().Source.ShouldNotBeNull();
		var detail = message.GetVisualDescendants().OfType<ScrollViewer>().Single().Content.ShouldBeOfType<TextBlock>();
		detail.Text.ShouldBe(body ?? "The server did not provide error details.");
		await host.HideAsync(CancellationToken.None);
		message.IsVisible.ShouldBeFalse();
		await host.ShowAsync(CancellationToken.None);
		message.IsVisible.ShouldBeTrue();
		RaiseNavigationStarted(host);
		container.Children.ShouldNotContain(message);
		await host.DisposeAsync();
		container.Children.ShouldBeEmpty();
	}

	[AvaloniaTest]
	public async Task Http_error_with_server_content_keeps_the_native_document_visible()
	{
		ObservedTaskGroup tasks = new(static (_, _) => Task.CompletedTask);
		Grid container = new();
		NativeWebView view = new();
		container.Children.Add(view);
		AvaloniaWebPageHost host = new("page", view, container,
			eventTasks: tasks, scriptInvoker: (_, _) => Task.FromResult<string?>("""{"status":403,"hasContent":true}"""));
		host.GetType().GetMethod("OnNavigationCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, [null, new WebViewNavigationCompletedEventArgs
			{
				Request = new Uri("https://example.test/forbidden"), IsSuccess = false
			}]);
		await Dispatcher.UIThread.InvokeAsync(static () => { });
		await tasks.CompleteAndDrainAsync();
		view.IsVisible.ShouldBeTrue();
		container.Children.ShouldHaveSingleItem().ShouldBeSameAs(view);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task An_old_document_inspection_cannot_replace_a_new_navigation_with_an_error()
	{
		ObservedTaskGroup tasks = new(static (_, _) => Task.CompletedTask);
		TaskCompletionSource<string?> inspection = new(TaskCreationOptions.RunContinuationsAsynchronously);
		Grid container = new();
		NativeWebView view = new();
		container.Children.Add(view);
		AvaloniaWebPageHost host = new("page", view, container,
			eventTasks: tasks, scriptInvoker: (_, _) => inspection.Task);
		var completions = 0;
		host.NavigationCompleted += (_, _) => completions++;
		host.GetType().GetMethod("OnNavigationCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, [null, new WebViewNavigationCompletedEventArgs { IsSuccess = false }]);
		await Dispatcher.UIThread.InvokeAsync(static () => { });
		RaiseNavigationStarted(host);
		inspection.SetResult("""{"status":503,"hasContent":false}""");
		await tasks.CompleteAndDrainAsync();
		completions.ShouldBe(0);
		container.Children.ShouldHaveSingleItem().ShouldBeSameAs(view);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task A_first_navigation_with_no_content_finishes_without_a_blank_or_error_view()
	{
		ObservedTaskGroup tasks = new(static (_, _) => Task.CompletedTask);
		Grid container = new();
		NativeWebView view = new();
		container.Children.Add(view);
		AvaloniaWebPageHost host = new("page", view, container, eventTasks: tasks,
			scriptInvoker: (_, _) => Task.FromResult<string?>("""{"status":204,"hasContent":false}"""));
		var events = new List<string>();
		host.NavigationStarted += (_, _) => events.Add("started");
		host.NavigationCompleted += (_, _) => events.Add("completed");
		host.NavigationFailed += (_, _) => events.Add("failed");
		RaiseNavigationStarted(host);
		RaiseNavigationCompleted(host, "https://example.test/empty", isSuccess: false);
		await tasks.CompleteAndDrainAsync();

		events.ShouldBe(["started", "completed"]);
		view.IsVisible.ShouldBeFalse();
		container.GetVisualDescendants().OfType<TextBlock>().Select(label => label.Text).ShouldContain("No page content returned");
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task A_recreated_adapter_is_not_waiting_on_its_predecessors_navigation()
	{
		var visibility = new RecordingNativeWebViewVisibilityController();
		var host = CreateHost(visibility);
		var events = new List<string>();
		host.NavigationStarted += (_, _) => events.Add("started");
		host.NavigationCompleted += (_, _) => events.Add("completed");
		RaiseAdapterCreated(host);
		RaiseNavigationStarted(host);
		host.GetType().GetMethod("OnAdapterDestroyed", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, [null, EventArgs.Empty]);
		RaiseAdapterCreated(host);

		events.ShouldBe(["started", "completed"]);
		visibility.States.ShouldBe([true, false, true]);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public void BrowserFactoryAcceptsDefaultWebView2Profile()
	{
		AvaloniaWebPageHostFactory factory = new(new Grid());

		factory.ConfigureEnvironment(Path.Combine("C:\\preview", "webview2"), profileName: null);
	}

	[AvaloniaTest]
	public async Task HostNavigatesShowsHidesReloadsAndDisposesBehindPortableContract()
	{
		Grid container = new();
		var host = await new AvaloniaWebPageHostFactory(container).CreateAsync("page-1", CancellationToken.None);
		Uri target = new("https://example.test/path");

		container.Children.Single().IsVisible.ShouldBeFalse();

		await host.NavigateAsync(target, CancellationToken.None);
		await host.ShowAsync(CancellationToken.None);
		container.Children.Single().IsVisible.ShouldBeTrue();
		await host.FocusAsync(CancellationToken.None);
		await host.HideAsync(CancellationToken.None);
		container.Children.Single().IsVisible.ShouldBeFalse();

		host.Source.ShouldBe(target);
		container.Children.ShouldHaveSingleItem();
		await host.DisposeAsync();
		container.Children.ShouldBeEmpty();
	}

	[AvaloniaTest]
	public async Task Document_capture_uses_fixed_script_and_preserves_utf16_fragment_exactly()
	{
		string? invokedScript = null;
		NativeWebView webView = new();
		AvaloniaWebPageHost host = new(
			"page-1",
			webView,
			new Grid(),
			scriptInvoker: (_, script) =>
			{
				invokedScript = script;
				return Task.FromResult<string?>(
					"""{"html":" \ud83d\ude00\n","totalLength":9}""");
			});

		var fragment = await host.ReadDocumentHtmlAsync(
			new WebPageDocumentRange(2, 4),
			CancellationToken.None);

		invokedScript.ShouldNotBeNull().ShouldContain("document.documentElement");
		invokedScript.ShouldContain("slice(2, 2 + 4)");
		fragment.ShouldBe(new WebPageDocumentFragment(
			" 😀\n",
			TotalLength: 9,
			NextOffset: 6));
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task MainFrameEventsPropagateSourceAndFailure()
	{
		var host = CreateHost(new RecordingNativeWebViewVisibilityController(), out var tasks);
		List<Uri> changed = [];
		List<Uri> popups = [];
		var completed = false;
		string? failure = null;
		host.SourceChanged += (_, uri) => changed.Add(uri);
		host.NavigationCompleted += (_, _) => completed = true;
		host.NewWindowRequested += (_, uri) => popups.Add(uri);
		host.NavigationFailed += (_, message) => failure = message;
		var type = host.GetType();

		await FinishNavigationAsync(host, "https://example.test/next", tasks);
		RaiseNavigationCompleted(host, "https://example.test/bad", isSuccess: false);
		type.GetMethod("OnPopupOpening", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, ["https://example.test/popup"]);
		await tasks.CompleteAndDrainAsync();

		changed.ShouldBe([new Uri("https://example.test/next")]);
		popups.ShouldBe([new Uri("https://example.test/popup")]);
		completed.ShouldBeTrue();
		failure!.Contains("https://example.test/bad", StringComparison.Ordinal).ShouldBeTrue();
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task PopupRequestIsHandledWhenPromotedToSavedWebPage()
	{
		Grid container = new();
		var host = await new AvaloniaWebPageHostFactory(container).CreateAsync("page-1", CancellationToken.None);
		Uri? popup = null;
		host.NewWindowRequested += (_, uri) => popup = uri;
		WebViewNewWindowRequestedEventArgs args = new()
		{
			Request = new Uri("https://example.test/popup")
		};

		host.GetType().GetMethod("OnNewWindowRequested", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, [null, args]);
		await Dispatcher.UIThread.InvokeAsync(static () => { });

		args.Handled.ShouldBeTrue();
		(popup?.AbsoluteUri.TrimEnd('/')).ShouldBe("https://example.test/popup");
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task NativeWebViewControllerIsVisibleOnlyWhileWebPageIsVisible()
	{
		Grid container = new();
		NativeWebView webView = new();
		RecordingNativeWebViewVisibilityController visibilityController = new();
		AvaloniaWebPageHost host = new(
			"page-1",
			webView,
			container,
			_ => visibilityController);

		host.GetType().GetMethod("OnAdapterCreated", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, [null, EventArgs.Empty]);
		await host.HideAsync(CancellationToken.None);
		await host.ShowAsync(CancellationToken.None);

		visibilityController.States.ShouldBe([true, false, true]);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task NativeSurfaceIsHiddenUntilNavigationCompletes()
	{
		RecordingNativeWebViewVisibilityController visibilityController = new();
		var host = CreateHost(visibilityController, out var tasks);
		RaiseAdapterCreated(host);

		RaiseNavigationStarted(host);
		await FinishNavigationAsync(host, "https://example.test/ready", tasks);

		visibilityController.States.ShouldBe([true, false, true]);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task NavigationLifecycleNotificationsPreserveWebViewCallbackOrder()
	{
		var host = CreateHost(new RecordingNativeWebViewVisibilityController(), out var tasks);
		List<string> notifications = [];
		host.NavigationStarted += (_, _) => notifications.Add("started");
		host.NavigationCompleted += (_, _) => notifications.Add("completed");

		RaiseNavigationStarted(host);
		await FinishNavigationAsync(host, "https://example.test/ready", tasks);

		notifications.ShouldBe(["started", "completed"]);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task NavigationLifecycleNotificationsAreMarshaledToTheUiThreadInOrder()
	{
		var host = CreateHost(new RecordingNativeWebViewVisibilityController(), out var tasks);
		List<(string Phase, bool IsUiThread)> notifications = [];
		host.NavigationStarted += (_, _) =>
			notifications.Add(("started", Dispatcher.UIThread.CheckAccess()));
		host.NavigationCompleted += (_, _) =>
			notifications.Add(("completed", Dispatcher.UIThread.CheckAccess()));

		await Task.Run(() =>
		{
			RaiseNavigationStarted(host);
			RaiseNavigationCompleted(host, "https://example.test/ready", isSuccess: true);
		});
		await tasks.WaitForIdleAsync();

		notifications.ShouldBe([("started", true), ("completed", true)]);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task TitlePollingFailureIsReportedWithoutReorderingNavigationLifecycle()
	{
		TaskCompletionSource<Exception> reported = new(
			TaskCreationOptions.RunContinuationsAsynchronously);
		ObservedTaskGroup group = new((_, exception) =>
		{
			reported.TrySetResult(exception);
			return Task.CompletedTask;
		});
		AvaloniaWebPageHost host = new(
			"page-1",
			new NativeWebView(),
			new Grid(),
			_ => new RecordingNativeWebViewVisibilityController(),
			eventTasks: group,
			uiTaskDispatcher: new ImmediateUiTaskDispatcher(),
			scriptInvoker: InspectSuccessfulDocument);
		List<string> notifications = [];
		host.NavigationStarted += (_, _) => notifications.Add("started");
		host.NavigationCompleted += (_, _) => notifications.Add("completed");

		RaiseNavigationStarted(host);
		await FinishNavigationAsync(host, "https://example.test/ready", group);

		notifications.ShouldBe(["started", "completed"]);
		(await reported.Task.WaitAsync(TestContext.CurrentContext.CancellationToken)).ShouldBeOfType<InvalidOperationException>();
		await group.CompleteAndDrainAsync();
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task NavigationCompletionEndsLoadingBeforeAnAbsoluteSourceIsAvailable()
	{
		var host = CreateHost(new RecordingNativeWebViewVisibilityController(), out var tasks);
		List<string> notifications = [];
		host.NavigationStarted += (_, _) => notifications.Add("started");
		host.NavigationCompleted += (_, _) => notifications.Add("completed");

		RaiseNavigationStarted(host);
		await FinishNavigationAsync(host, string.Empty, tasks);

		notifications.ShouldBe(["started", "completed"]);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task CompletingNavigationDoesNotRevealHiddenPage()
	{
		RecordingNativeWebViewVisibilityController visibilityController = new();
		var host = CreateHost(visibilityController, out var tasks);
		RaiseAdapterCreated(host);
		RaiseNavigationStarted(host);
		await host.HideAsync(CancellationToken.None);

		await FinishNavigationAsync(host, "https://example.test/ready", tasks);

		visibilityController.States[^1].ShouldBeFalse();
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task RevealingThePageAfterNavigationRequestsANativeRepaint()
	{
		RecordingNativeWebViewVisibilityController visibilityController = new();
		var host = CreateHost(visibilityController, out var tasks);
		RaiseAdapterCreated(host);
		await host.ShowAsync(CancellationToken.None);
		var repaintsBeforeNavigation = visibilityController.RepaintRequests;

		RaiseNavigationStarted(host);
		await FinishNavigationAsync(host, "https://example.test/ready", tasks);

		visibilityController.States[^1].ShouldBeTrue();
		visibilityController.RepaintRequests.ShouldBe(repaintsBeforeNavigation + 1);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task StayingHiddenAfterNavigationRequestsNoNativeRepaint()
	{
		RecordingNativeWebViewVisibilityController visibilityController = new();
		var host = CreateHost(visibilityController, out var tasks);
		RaiseAdapterCreated(host);
		await host.HideAsync(CancellationToken.None);
		var repaintsBeforeNavigation = visibilityController.RepaintRequests;

		RaiseNavigationStarted(host);
		await FinishNavigationAsync(host, "https://example.test/ready", tasks);

		visibilityController.RepaintRequests.ShouldBe(repaintsBeforeNavigation);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task MonitorEvaluationReadsPlainAndWrappedJson()
	{
		const string data = """
			{"documentUrl":"https://example.test/builds","observation":{"activity":{"count":2,"value":null,"match":null},"revision":null}}
			""";
		foreach (var response in new[] { data, System.Text.Json.JsonSerializer.Serialize(data) })
		{
			await using AvaloniaWebPageHost host = new("tab", new NativeWebView(), new Grid(),
				scriptInvoker: (_, _) => Task.FromResult<string?>(response));
			var result = await host.EvaluateMonitorAsync(new WebMonitorDomQuery(
				new WebMonitorExtractor(".running", WebMonitorValueSource.Count, null, null, null), null, false),
				CancellationToken.None);
			result.DocumentUrl.AbsoluteUri.ShouldBe("https://example.test/builds");
			result.Observation!.Activity.ShouldBe(true);
		}
	}

	[AvaloniaTest]
	public async Task MonitorEvaluationChecksCancellationBeforeWebViewDispatch()
	{
		var host = CreateHost(new RecordingNativeWebViewVisibilityController());
		using CancellationTokenSource cancellation = new();
		cancellation.Cancel();

		await Should.ThrowAsync<OperationCanceledException>(
			() => host.EvaluateMonitorAsync(query: null, cancellation.Token));

		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task MonitorEvaluationChecksCancellationAgainAfterUiDispatchWasQueued()
	{
		var host = CreateHost(new RecordingNativeWebViewVisibilityController());
		using CancellationTokenSource cancellation = new();
		using ManualResetEventSlim dispatchQueued = new();

		var evaluation = Task.Run(async () =>
		{
			var pending =
				host.EvaluateMonitorAsync(query: null, cancellation.Token);
			dispatchQueued.Set();
			return await pending;
		});

		dispatchQueued.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
		cancellation.Cancel();

		await Should.ThrowAsync<OperationCanceledException>(() => evaluation);
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task Process_attribution_is_read_through_the_existing_native_host()
	{
		WebViewProcessAttribution expected = new([20], [100, 101]);
		RecordingWebView2ProcessInfoReader reader = new(expected);
		AvaloniaWebPageHost host = new(
			"page-1",
			new NativeWebView(),
			new Grid(),
			processInfoReader: reader);

		var actual = await host.ReadProcessAttributionAsync(CancellationToken.None);

		actual.ShouldBeSameAs(expected);
		reader.ReadCount.ShouldBe(1);
		reader.WasOnUiThread.ShouldBeTrue();
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task Native_process_reader_reports_an_uninitialized_adapter_as_unavailable()
	{
		WindowsWebView2ProcessInfoReader reader = new();

		var action = () => reader.ReadAsync(new NativeWebView(), CancellationToken.None);

		var exception = await action.ShouldThrowAsync<InvalidOperationException>();
		exception.Message.ShouldBe("The selected web tab has no active WebView2 adapter.");
	}

	[AvaloniaTest]
	public async Task MonitorEvaluationDelegatesDirectlyToNativeWebView()
	{
		var host = new AvaloniaWebPageHost("tab", new NativeWebView(), new Grid());
		WebMonitorDomQuery query = new(
			Activity: null,
			Revision: null,
			ActivityWhenExtractorMissing: false);

		var exception = await Should.ThrowAsync<InvalidOperationException>(
			() => host.EvaluateMonitorAsync(query, CancellationToken.None));

		exception.Message.ShouldContain("Unable to invoke script before any page was loaded");
		await host.DisposeAsync();
	}

	[AvaloniaTest]
	public async Task DisposingCapturesTheHolderWindowBeforeRemovalAndDestroysItAfterADelay()
	{
		NativeWebView webView = new();
		Grid container = new();
		container.Children.Add(webView);
		var capturedWhileAttached = false;
		List<nint> destroyed = [];
		AvaloniaWebPageHost host = new(
			"page-1",
			webView,
			container,
			_ => new RecordingNativeWebViewVisibilityController(),
			captureHolderWindow: view =>
			{
				capturedWhileAttached = container.Children.Contains(view);
				return 42;
			},
			destroyHolderWindow: destroyed.Add);

		await host.DisposeAsync();

		capturedWhileAttached.ShouldBeTrue();
		container.Children.ShouldNotContain(webView);
		destroyed.ShouldBeEmpty();
		var deadline = DateTime.UtcNow + AvaloniaWebPageHost.HolderWindowDestroyDelay + TimeSpan.FromSeconds(5);
		while (destroyed.Count == 0 && DateTime.UtcNow < deadline)
		{
			Dispatcher.UIThread.RunJobs();
			await Task.Delay(50);
		}

		destroyed.ShouldBe([42]);
	}

	private static AvaloniaWebPageHost CreateHost(
		RecordingNativeWebViewVisibilityController visibilityController) =>
		CreateHost(visibilityController, out _);

	private static AvaloniaWebPageHost CreateHost(
		RecordingNativeWebViewVisibilityController visibilityController, out ObservedTaskGroup tasks)
	{
		tasks = new(static (_, _) => Task.CompletedTask);
		return new("page-1", new NativeWebView(), new Grid(), _ => visibilityController,
			eventTasks: tasks, scriptInvoker: InspectSuccessfulDocument);
	}

	private static Task<string?> InspectSuccessfulDocument(NativeWebView view, string script) =>
		Task.FromResult<string?>("""{"status":200,"hasContent":false}""");

	private static void RaiseAdapterCreated(AvaloniaWebPageHost host) =>
		host.GetType().GetMethod("OnAdapterCreated", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, [null, EventArgs.Empty]);

	private static void RaiseNavigationStarted(AvaloniaWebPageHost host) =>
		host.GetType().GetMethod("OnNavigationStarted", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, [null, null]);

	private static Task FinishNavigationAsync(AvaloniaWebPageHost host, string url, ObservedTaskGroup tasks)
	{
		RaiseNavigationCompleted(host, url, isSuccess: true);
		return tasks.WaitForIdleAsync();
	}

	private static void RaiseNavigationCompleted(AvaloniaWebPageHost host, string url, bool isSuccess) =>
		host.GetType().GetMethod("OnNavigationCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(host, [null, new WebViewNavigationCompletedEventArgs
			{
				Request = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null,
				IsSuccess = isSuccess
			}]);

	private sealed class RecordingNativeWebViewVisibilityController : INativeWebViewVisibilityController
	{
		public List<bool> States { get; } = [];

		public int RepaintRequests { get; private set; }

		public void SetVisible(bool visible) => States.Add(visible);

		public void RequestRepaint() => RepaintRequests++;
	}

	private sealed class RecordingWebView2ProcessInfoReader(
		WebViewProcessAttribution attribution) : IWebView2ProcessInfoReader
	{
		internal int ReadCount { get; private set; }

		internal bool WasOnUiThread { get; private set; }

		public Task<WebViewProcessAttribution> ReadAsync(
			NativeWebView webView,
			CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			ReadCount++;
			WasOnUiThread = Dispatcher.UIThread.CheckAccess();
			return Task.FromResult(attribution);
		}
	}
}
