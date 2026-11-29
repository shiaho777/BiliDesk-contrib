using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using BiliDesk;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.ViewModels;
using BiliDesk.Views.Pages;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        Application.ResourceAssembly = typeof(App).Assembly;
        var app = new App();
        app.InitializeComponent();
        _ = app.Dispatcher.InvokeAsync(async () =>
        {
            var exitCode = 0;
            try
            {
                await VerifyAsync();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                exitCode = 1;
            }
            finally
            {
                app.Shutdown(exitCode);
            }
        }, DispatcherPriority.ApplicationIdle);
        return app.Run();
    }

    private static async Task VerifyAsync()
    {
        var handler = new SearchHandler();
        using var http = new HttpClient(handler);
        SetApiField("_http", http);
        SetApiField("_buvid3", "verification-buvid3");
        SetApiField("_buvid4", "verification-buvid4");
        SetApiField("_wbiKeys", (new string('a', 32), new string('b', 32)));

        var vm = new SearchViewModel { Kind = ContentKind.Video };
        var view = new SearchPage { DataContext = vm };
        var sortButtons = Descendants(view).OfType<RadioButton>()
            .Where(button => button.GroupName == "VideoSearchSort").ToArray();
        var comprehensive = sortButtons.Single(button => Equals(button.Content, "综合排序"));
        var latest = sortButtons.Single(button => Equals(button.Content, "最新发布"));
        var sortPanel = (StackPanel)LogicalTreeHelper.GetParent(latest);
        await SettleAsync();
        Check(sortPanel.Visibility == Visibility.Collapsed, "Hide sorting before the first search.");
        Check(comprehensive.IsChecked == true && latest.IsChecked == false, "Default to comprehensive.");

        vm.Keyword = "Windows 11";
        await vm.SearchAsync();
        await SettleAsync();
        Check(sortPanel.Visibility == Visibility.Visible, "Show sorting for a submitted video search.");
        Check(handler.Requests[0] == new SearchRequest("Windows 11", "video", "1", null), "Default request.");
        Check(vm.HasMore && vm.Results.Single().Bvid == "comprehensive-1", "Default results.");

        handler.HoldComprehensivePageTwo = true;
        var oldPage = vm.LoadMoreAsync();
        await WaitUntilAsync(() => handler.Requests.Count == 2, "Start the old pagination request.");
        Check(handler.Requests[1] == new SearchRequest("Windows 11", "video", "2", null), "Default page two.");
        vm.Keyword = "unsent draft";
        var resetCount = 0;
        vm.ScrollToTopRequested += () => resetCount++;
        latest.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        await WaitUntilAsync(() => vm.IsLatestSort && !vm.Searching &&
            vm.Results.FirstOrDefault()?.Bvid == "latest-1", "Select latest from the WPF binding.");
        Check(resetCount == 1, "Changing sort goes back to the top.");
        Check(vm.Keyword == "unsent draft", "The input draft stays unchanged.");
        Check(handler.Requests[2] == new SearchRequest("Windows 11", "video", "1", "pubdate"),
            "Sort the last submitted keyword and start at page one.");
        Check(latest.IsChecked == true && comprehensive.IsChecked == false, "Latest appears selected.");

        handler.ReleaseOldPage();
        await oldPage;
        Check(vm.Results.Single().Bvid == "latest-1", "Ignore the response from the previous sort.");
        await vm.LoadMoreAsync();
        Check(handler.Requests[3] == new SearchRequest("Windows 11", "video", "2", "pubdate"),
            "Keep the sort order on page two.");
        Check(vm.Results.Select(item => item.Bvid).SequenceEqual(["latest-1", "latest-2"]),
            "Latest results append in server order.");

        vm.RetryCommand.Execute(null);
        await WaitUntilAsync(() => handler.Requests.Count == 5 && !vm.Searching, "Retry the sorted search.");
        Check(handler.Requests[4] == new SearchRequest("Windows 11", "video", "1", "pubdate"),
            "Retry retains the submitted keyword and sort.");

        vm.Keyword = "Windows 11";
        vm.Kind = ContentKind.Live;
        await WaitUntilAsync(() => handler.Requests.Count == 6 && !vm.Searching, "Change to live search.");
        Check(sortPanel.Visibility == Visibility.Collapsed, "Hide the video sort in live search.");
        Check(handler.Requests[5] == new SearchRequest("Windows 11", "live_room", "1", null),
            "Video order is not sent to live search.");
        vm.Kind = ContentKind.Video;
        await WaitUntilAsync(() => handler.Requests.Count == 7 && !vm.Searching, "Return to videos.");
        Check(sortPanel.Visibility == Visibility.Visible, "Restore the controls when returning to videos.");
        Check(handler.Requests[6] == new SearchRequest("Windows 11", "video", "1", "pubdate"),
            "Remember the video sort across categories.");

        comprehensive.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        await WaitUntilAsync(() => handler.Requests.Count == 8 && !vm.Searching, "Switch back to comprehensive.");
        Check(handler.Requests[7] == new SearchRequest("Windows 11", "video", "1", null),
            "Switching back starts at page one with default ordering.");
        Check(comprehensive.IsChecked == true && latest.IsChecked == false, "Comprehensive appears selected.");
        Console.WriteLine("PASS: WPF sort bindings, first page, pagination, stale results, retry, and category isolation.");
    }

    private static void SetApiField(string name, object value)
        => typeof(ApiClient).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Svc.Api, value);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject element)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    private static async Task SettleAsync()
        => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    private static async Task WaitUntilAsync(Func<bool> predicate, string message)
    {
        for (var attempt = 0; attempt < 200 && !predicate(); attempt++)
            await Task.Delay(15);
        Check(predicate(), message);
        await SettleAsync();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record SearchRequest(string Keyword, string Kind, string Page, string? Order);

    private sealed class SearchHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _oldPage =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<SearchRequest> Requests { get; } = [];
        public bool HoldComprehensivePageTwo { get; set; }

        public void ReleaseOldPage() => _oldPage.SetResult(SearchResponse("comprehensive-2"));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.RequestUri?.AbsolutePath == "/x/web-interface/wbi/search/type",
                $"Unexpected request: {request.RequestUri}");
            var query = request.RequestUri!.Query.TrimStart('?').Split('&')
                .Select(part => part.Split('=', 2))
                .ToDictionary(parts => parts[0], parts => Uri.UnescapeDataString(parts[1]));
            var search = new SearchRequest(query["keyword"], query["search_type"], query["page"],
                query.GetValueOrDefault("order"));
            Requests.Add(search);
            if (search.Kind == "live_room")
                return Task.FromResult(SearchResponse());
            if (HoldComprehensivePageTwo && search is { Page: "2", Order: null })
                return _oldPage.Task.WaitAsync(token);

            var label = search.Order == "pubdate" ? "latest" : "comprehensive";
            return Task.FromResult(SearchResponse($"{label}-{search.Page}"));
        }

        private static HttpResponseMessage SearchResponse(string? bvid = null)
        {
            var results = new List<object>();
            if (bvid != null) results.Add(new { bvid, title = bvid, pubdate = 1795950000 });
            var json = JsonSerializer.Serialize(new { code = 0, data = new { numResults = 45, result = results } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
