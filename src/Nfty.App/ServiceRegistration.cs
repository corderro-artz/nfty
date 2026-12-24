using Microsoft.Extensions.DependencyInjection;
using Nfty.App.Models;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Output;

namespace Nfty.App;

/// <summary>Registers every head-agnostic service and ViewModel. A head adds only the services
/// that need a window — the file picker, the folder revealer and the clipboard — on top.</summary>
public static class ServiceRegistration
{
    /// <summary>Registers the shared services and view-model factories for an application head.</summary>
    /// <param name="services">The container to extend.</param>
    /// <returns>The same container, ready for platform-specific service overrides.</returns>
    public static IServiceCollection AddNftyApp(this IServiceCollection services)
    {
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<IStatusService, StatusService>();
        services.AddSingleton<IFilePickerService, FilePickerService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<ICookBookSession, CookBookSession>();
        // Singleton: at most one Kitchen is open at a time, which is the mockup's own rule - the
        // workspace chip is "fixed for every item below it".
        services.AddSingleton<IKitchenSession, KitchenSession>();

        // The .nfty store, and the things that live in it. Built by hand rather than by type so the
        // Kitchen session reaches the store (rule 3 of its discovery order).
        services.AddSingleton<IStateStore>(sp => StateStore.ForThisMachine(sp.GetRequiredService<IKitchenSession>()));
        services.AddSingleton<IRecentsService>(sp =>
            new RecentsService(sp.GetRequiredService<IStateStore>()));
        services.AddSingleton<IPaletteService>(sp =>
            new PaletteService(sp.GetRequiredService<IStateStore>()));
        services.AddSingleton<IEditorViewState>(sp =>
            new EditorViewStateService(sp.GetRequiredService<IStateStore>()));
        services.AddSingleton<IViewerWindowState>(sp =>
            new ViewerWindowStateService(sp.GetRequiredService<IStateStore>()));
        services.AddSingleton<IParallelismSetting>(sp =>
            new ParallelismSettingService(sp.GetRequiredService<IStateStore>(),
                () => Environment.GetEnvironmentVariable(ParallelismSettingService.EnvironmentVariable)));
        services.AddSingleton<IAppSettings>(sp => new AppSettingsService(sp.GetRequiredService<IStateStore>()));
        // The Pinata key lives in the OS credential store, never in .nfty: see ISecretStore.
        services.AddSingleton<ISecretStore>(_ => SecretStores.ForThisMachine());
        services.AddSingleton<IPublishingSettings>(sp => new PublishingSettingsService(
            sp.GetRequiredService<IStateStore>(), sp.GetRequiredService<ISecretStore>()));
        // The GitHub token lives in the same credential store; only the login is in settings.json.
        services.AddSingleton<IGitHubAccount>(sp => new GitHubAccountService(
            sp.GetRequiredService<IStateStore>(), sp.GetRequiredService<ISecretStore>()));
        // The Community page's two stores live in .nfty/community: the cached list and previews, and
        // which entries the user has seen. Browsing is token-free, so neither takes the account.
        services.AddSingleton<ICommunityCache>(sp =>
            new CommunityCache(CommunityCache.RootFor(sp.GetRequiredService<IStateStore>())));
        services.AddSingleton<ICommunitySeen>(sp =>
            new CommunitySeen(CommunityCache.RootFor(sp.GetRequiredService<IStateStore>())));
        // Share and unshare runs, and the pending list, share ONE serialization for the whole app.
        services.AddSingleton<IShareBackend>(sp => new GitHubShareBackend(sp.GetRequiredService<IGitHubAccount>()));
        services.AddSingleton<ICommunitySharing>(sp => new CommunitySharing(
            sp.GetRequiredService<IShareBackend>(), sp.GetRequiredService<ICommunityCache>(), sp.GetRequiredService<IGitHubAccount>()));
        // A fresh page each time it is opened (Landing's button, a later task, calls this). Opening a
        // downloaded Set is the Set-browser route Landing takes: a busy card, then the browser.
        services.AddTransient<Func<CommunityViewModel>>(sp => () => new CommunityViewModel(
            sp.GetRequiredService<ICommunityCache>(), sp.GetRequiredService<ICommunitySeen>(),
            sp.GetRequiredService<IGitHubAccount>(), sp.GetRequiredService<INavigationService>(),
            sp.GetRequiredService<IDialogService>(), sp.GetRequiredService<IStatusService>(),
            path => OpenDownloadedSet(sp, path), sp.GetRequiredService<IUrlOpener>(),
            http: sp.GetRequiredService<CommunityHttp>().Client, sharing: sp.GetRequiredService<ICommunitySharing>(),
            endpoints: sp.GetRequiredService<Nfty.Core.Publish.Community.CommunityEndpoints>()));
        // Where the gallery lives, for the page's report link (the share and sign-in services read the same record).
        services.AddSingleton(Nfty.Core.Publish.Community.CommunityEndpoints.Default);
        // The one unauthenticated client downloads use: no token ever rides on it, and no overall
        // timeout (CommunityDownload stalls out on its own when bytes stop arriving).
        services.AddSingleton<CommunityHttp>();
        services.AddSingleton<IUrlOpener, NoopUrlOpener>();
        // Which files Windows opens with nfty: the registrar on Windows, a refusal elsewhere (the
        // Settings card hides its SYSTEM tab then). Reads only until the user presses Apply.
        services.AddSingleton<IFileAssociations>(_ => FileAssociations.ForThisMachine());
        services.AddSingleton<IImageBridge, ImageBridge>();
        services.AddSingleton<IFolderRevealer, NoopFolderRevealer>();
        services.AddSingleton<IClipboardService, NoopClipboardService>();

        services.AddSingleton<IChildWindows, ChildWindows>();
        services.AddSingleton(sp => new ShellViewModel(
            sp.GetRequiredService<INavigationService>(), sp.GetRequiredService<IDialogService>(),
            sp.GetRequiredService<IThemeService>(), sp.GetRequiredService<IStatusService>(),
            sp.GetRequiredService<IKitchenSession>(), sp.GetRequiredService<ICookBookSession>(),
            sp.GetRequiredService<IParallelismSetting>(),
            settingsCard: () => new SettingsDialogViewModel(sp.GetRequiredService<IDialogService>(),
                sp.GetRequiredService<IParallelismSetting>(), sp.GetRequiredService<IAppSettings>(),
                sp.GetRequiredService<IThemeService>(), sp.GetRequiredService<IPublishingSettings>(),
                sp.GetRequiredService<IRecentsService>(), sp.GetRequiredService<IStateStore>(),
                sp.GetRequiredService<IFolderRevealer>(), sp.GetRequiredService<IViewerWindowState>(),
                sp.GetRequiredService<IEditorViewState>(), sp.GetRequiredService<IFileAssociations>(),
                sp.GetRequiredService<IGitHubAccount>(), sp.GetRequiredService<IUrlOpener>(),
                sp.GetRequiredService<IClipboardService>()),
            general: sp.GetRequiredService<IAppSettings>(),
            childWindows: sp.GetRequiredService<IChildWindows>()));
        services.AddTransient<HelpViewModel>();
        services.AddTransient<NewCookBookViewModel>();
        services.AddTransient<NewRecipeViewModel>();
        services.AddTransient<NewIngredientViewModel>();
        // Built by hand rather than by type so Landing reaches the .nfty store, which is how it
        // finds a folder to unpack the built-in demo CookBook into. Constructed by type it would get
        // the optional parameter's null and quietly unpack the demo into the temp folder instead.
        services.AddTransient(sp => new LandingViewModel(
            sp.GetRequiredService<INavigationService>(),
            sp.GetRequiredService<IDialogService>(),
            sp.GetRequiredService<IFilePickerService>(),
            sp.GetRequiredService<IRecentsService>(),
            sp.GetRequiredService<ICookBookSession>(),
            sp.GetRequiredService<Func<LoadedCookBook, ExplorerViewModel>>(),
            sp.GetRequiredService<Func<LoadedSet, SetBrowserViewModel>>(),
            sp.GetRequiredService<Func<LoadedIngredient, LoadedCookBook, string, IngredientEditorViewModel>>(),
            sp.GetRequiredService<IKitchenSession>(),
            sp.GetRequiredService<IStateStore>(),
            sp.GetRequiredService<Func<Nfty.App.Rise.RiseSource, RiseViewModel>>(),
            sp.GetRequiredService<IStatusService>(),
            sp.GetRequiredService<IImageBridge>(),
            sp.GetRequiredService<IParallelismSetting>(),
            viewer: sp.GetService<IViewerHost>(),
            settings: sp.GetRequiredService<IAppSettings>(),
            bookCandidates: () => BookCandidates(sp),
            community: sp.GetRequiredService<Func<CommunityViewModel>>(),
            communityCache: sp.GetRequiredService<ICommunityCache>(),
            communitySeen: sp.GetRequiredService<ICommunitySeen>(),
            publishing: sp.GetRequiredService<IPublishingSettings>()));

        services.AddSingleton<Func<LoadedIngredient, LoadedRecipe, LoadedCookBook, Func<bool>, IngredientEditorViewModel>>(sp =>
            (ing, recipe, book, isEditing) => RememberOnSave(sp, new IngredientEditorViewModel(ing, recipe, book,
                sp.GetRequiredService<IImageBridge>(),
                sp.GetRequiredService<INavigationService>(),
                sp.GetRequiredService<ICookBookSession>(),
                sp.GetRequiredService<IDialogService>(),
                sp.GetRequiredService<IFilePickerService>(),
                // The open workspace, so the editor's reference panel can borrow loose .igt files.
                // Null is a normal state (nothing requires a Kitchen), but the shipped app always has
                // the session registered — a factory that omitted it would leave the whole "From the
                // Kitchen" section permanently empty with nothing saying why.
                looseSavePath: null,
                kitchen: sp.GetRequiredService<IKitchenSession>(),
                // The app-wide saved swatches. The editor defaults to an in-memory palette when this
                // is omitted, which is right for a test and wrong for the app: without it every
                // swatch the author saved would be gone at the next launch.
                palette: sp.GetRequiredService<IPaletteService>(),
                // The Explorer's edit lock. The pencil opens this editor in either state — it is
                // also how you look at a layer — but Save rewrites the layer's manifest and
                // persists the whole book, which is exactly what the lock refuses everywhere else.
                isEditing: isEditing,
                // How the canvas was last set up to LOOK — the pixel grid, its step, the preview
                // size, which half of the rail. Omitted, the editor keeps them for the session only,
                // which is right for a test and wrong for an author who picks the same lattice step
                // on every layer they open.
                viewState: sp.GetRequiredService<IEditorViewState>(),
                rise: sp.GetRequiredService<Func<Nfty.App.Rise.RiseSource, RiseViewModel>>())));

        // Loose (.igt) editor: same editor, but with a save-straight-to-.igt path and the synthetic
        // wrapper book it owns. Built directly (not via the cookbook editor factory) so it can pass
        // looseSavePath and the synthetic book.
        services.AddSingleton<Func<LoadedIngredient, LoadedCookBook, string, IngredientEditorViewModel>>(sp =>
            (ing, book, path) =>
            {
                // Recording the recent here, at the composition root, rather than in each caller:
                // every route into a loose editor is an "open" the user expects to find again, but
                // only Landing's remembered to record one - a loose ingredient created from the
                // Explorer opened fine and then vanished from Recents. One rule beats N callers each
                // having to remember, and it keeps IRecentsService out of the Explorer's constructor.
                sp.GetRequiredService<IRecentsService>()
                  .Add(new RecentItem(ing.Manifest.Name, $"loose ingredient · {ing.Manifest.Variants.Count} variants",
                                      path, Loose: true));
                return WithViewer(sp, new IngredientEditorViewModel(ing, book.Recipes[0], book,
                    sp.GetRequiredService<IImageBridge>(), sp.GetRequiredService<INavigationService>(),
                    sp.GetRequiredService<ICookBookSession>(),
                    sp.GetRequiredService<IDialogService>(), sp.GetRequiredService<IFilePickerService>(),
                    looseSavePath: path,
                    kitchen: sp.GetRequiredService<IKitchenSession>(),
                    palette: sp.GetRequiredService<IPaletteService>(),
                    viewState: sp.GetRequiredService<IEditorViewState>(),
                    rise: sp.GetRequiredService<Func<Nfty.App.Rise.RiseSource, RiseViewModel>>()));
            });

        // The Rise page, built over a source. The factory the "Rise" buttons call; the page owns the
        // source it is handed and disposes it.
        services.AddSingleton<Func<Nfty.App.Rise.RiseSource, RiseViewModel>>(sp =>
            source => RememberOnRiseSave(sp, new RiseViewModel(source,
                sp.GetRequiredService<IImageBridge>(),
                sp.GetRequiredService<INavigationService>(),
                sp.GetRequiredService<IDialogService>(),
                sp.GetRequiredService<IFilePickerService>(),
                sp.GetRequiredService<IStatusService>(),
                sp.GetService<IParallelismSetting>())));

        services.AddSingleton<Func<LoadedCookBook, CookDialogViewModel>>(sp =>
            book => new CookDialogViewModel(book,
                sp.GetRequiredService<IFilePickerService>(),
                sp.GetRequiredService<IFolderRevealer>(),
                sp.GetRequiredService<IDialogService>(),
                sp.GetRequiredService<IParallelismSetting>(), sourcePath: sp.GetRequiredService<ICookBookSession>().SourcePath));

        services.AddSingleton<Func<LoadedCookBook, ExplorerViewModel>>(sp =>
            book => WithViewer(sp, new ExplorerViewModel(book,
                sp.GetRequiredService<INavigationService>(),
                sp.GetRequiredService<IDialogService>(),
                sp.GetRequiredService<IImageBridge>(),
                sp.GetRequiredService<Func<LoadedIngredient, LoadedRecipe, LoadedCookBook, Func<bool>, IngredientEditorViewModel>>(),
                sp.GetRequiredService<Func<LoadedCookBook, CookDialogViewModel>>(),
                sp.GetRequiredService<ICookBookSession>(),
                sp.GetRequiredService<IFilePickerService>(),
                sp.GetRequiredService<Func<LoadedIngredient, LoadedCookBook, string, IngredientEditorViewModel>>(),
                sp.GetRequiredService<IStatusService>(),
                sp.GetRequiredService<IKitchenSession>(),
                sp.GetRequiredService<IClipboardService>(),
                // So a finished cook can hand you the Set it just wrote. Export lives on the
                // browser and nowhere else, and without this the only route to it from the book you
                // cooked was back to Landing and open the folder by hand.
                sp.GetRequiredService<Func<LoadedSet, SetBrowserViewModel>>(),
                sp.GetRequiredService<Func<Nfty.App.Rise.RiseSource, RiseViewModel>>(),
                // A new loose recipe opens on its own page, as it does from Landing. Resolved when
                // the factory runs, so the singleton is not asked for while it is being built.
                sp.GetRequiredService<Func<LoadedCookBook, ExplorerViewModel>>(),
                sp.GetRequiredService<IRecentsService>(),
                sp.GetRequiredService<IParallelismSetting>(),
                sp.GetRequiredService<IPaletteService>())));

        services.AddSingleton<Func<LoadedSet, SetBrowserViewModel>>(sp => set => WithViewer(sp, new SetBrowserViewModel(
            set, sp.GetRequiredService<IFilePickerService>(), sp.GetRequiredService<IDialogService>(),
            sp.GetRequiredService<IStatusService>(), sp.GetRequiredService<IFolderRevealer>(),
            // The CookBooks this app can name, for the export dialog to check against the hash the
            // Set recorded. The open book first - cooking from it and exporting the result is the
            // ordinary path - then whatever was opened recently. Only a HASH match is accepted, so
            // the list is a shortlist rather than a guess.
            () => BookCandidates(sp),
            // Rise this Set's assets: Back returns here, to the same browser and selection.
            rise: sp.GetRequiredService<Func<Nfty.App.Rise.RiseSource, RiseViewModel>>(),
            nav: sp.GetRequiredService<INavigationService>(),
            bridge: sp.GetRequiredService<IImageBridge>(),
            threads: sp.GetRequiredService<IParallelismSetting>(),
            publishing: sp.GetRequiredService<IPublishingSettings>(),
            clipboard: sp.GetRequiredService<IClipboardService>(),
            shareCard: sp.GetRequiredService<Nfty.Core.Publish.Community.CommunityEndpoints>().SubmissionsEnabled
                ? sp.GetRequiredService<Func<ShareSource, ShareDialogViewModel>>() : null)));

        // The community share card. Connect GitHub… opens Settings on its PUBLISHING page, where the
        // device flow lives, so there is one place the account is connected. The run itself is
        // the community sharing service (serialized app-wide, remembering the pull request as pending).
        services.AddSingleton<IShareRepo>(sp => new GitHubShareRepo(sp.GetRequiredService<IGitHubAccount>(), sp.GetRequiredService<ICommunityCache>()));
        services.AddSingleton<IShareChecker>(sp => new ShareChecker(sp.GetRequiredService<IParallelismSetting>()));
        services.AddSingleton<Func<ShareSource, ShareDialogViewModel>>(sp => source => new ShareDialogViewModel(
            source, sp.GetRequiredService<IDialogService>(), sp.GetRequiredService<IGitHubAccount>(),
            sp.GetRequiredService<ICommunityCache>(), sp.GetRequiredService<IShareRepo>(),
            sp.GetRequiredService<IShareChecker>(), bridge: sp.GetRequiredService<IImageBridge>(),
            run: (request, info, progress, ct) => sp.GetRequiredService<ICommunitySharing>().ShareAsync(request, info, progress, ct),
            urls: sp.GetRequiredService<IUrlOpener>(), clipboard: sp.GetService<IClipboardService>(),
            // The gallery's own tag list, as the cache last fetched or kept it.
            tags: () => sp.GetRequiredService<ICommunityCache>().Tags,
            // None kept yet (the Community page was never opened): fetch the list and its tags now. The fresh
            // list also makes the duplicate check current.
            refreshTags: ct => sp.GetRequiredService<ICommunityCache>().RefreshAsync(ct),
            connect: () => sp.GetRequiredService<IDialogService>().ShowAsync<object>(
                new SettingsDialogViewModel(sp.GetRequiredService<IDialogService>(),
                    sp.GetRequiredService<IParallelismSetting>(), sp.GetRequiredService<IAppSettings>(),
                    sp.GetRequiredService<IThemeService>(), sp.GetRequiredService<IPublishingSettings>(),
                    sp.GetRequiredService<IRecentsService>(), sp.GetRequiredService<IStateStore>(),
                    sp.GetRequiredService<IFolderRevealer>(), sp.GetRequiredService<IViewerWindowState>(),
                    sp.GetRequiredService<IEditorViewState>(), sp.GetRequiredService<IFileAssociations>(),
                    sp.GetRequiredService<IGitHubAccount>(), sp.GetRequiredService<IUrlOpener>(),
                    sp.GetRequiredService<IClipboardService>()) { Tab = SettingsTab.Publishing })));

        return services;
    }

    /// <summary>Reads candidates when requested, keeping the current book ahead of recent paths.</summary>
    private static IReadOnlyList<string> BookCandidates(IServiceProvider services)
    {
        var paths = new List<string>();
        if (services.GetRequiredService<ICookBookSession>().SourcePath is { Length: > 0 } open)
            paths.Add(open);
        paths.AddRange(services.GetRequiredService<IRecentsService>().Items.Select(item => item.Path));
        return paths;
    }

    /// <summary>
    /// Registers the viewer host for a head with no second window (a single-view platform): the
    /// viewer is drawn full-screen over the shell instead of in a window of its own.
    /// </summary>
    /// <param name="services">The container.</param>
    /// <returns>The container.</returns>
    public static IServiceCollection AddOverlayViewerHost(this IServiceCollection services) =>
        services.AddSingleton<IViewerHost, OverlayViewerHost>();

    /// <summary>
    /// Re-records a CookBook's Recent entry whenever the Rise page saves depth into it — the same
    /// rule as <see cref="RememberOnSave"/>, for the other page that writes a book.
    /// </summary>
    internal static RiseViewModel RememberOnRiseSave(IServiceProvider sp, RiseViewModel rise)
    {
        var session = sp.GetRequiredService<ICookBookSession>();
        var recents = sp.GetRequiredService<IRecentsService>();
        rise.Viewer = sp.GetService<IViewerHost>();
        rise.Saved += book =>
        {
            if (session.SourcePath is { } path)
                recents.Add(new RecentItem(book.Manifest.Name, LandingViewModel.RecentMeta(book), path, false));
        };
        return rise;
    }

    private static ExplorerViewModel WithViewer(IServiceProvider sp, ExplorerViewModel vm)
    {
        vm.Viewer = sp.GetService<IViewerHost>();
        return vm;
    }

    private static SetBrowserViewModel WithViewer(IServiceProvider sp, SetBrowserViewModel vm)
    {
        vm.Viewer = sp.GetService<IViewerHost>();
        return vm;
    }

    private static IngredientEditorViewModel WithViewer(IServiceProvider sp, IngredientEditorViewModel vm)
    {
        vm.Viewer = sp.GetService<IViewerHost>();
        return vm;
    }

    /// <summary>
    /// Re-records a CookBook's Recent entry whenever an editor saves into it.
    /// </summary>
    /// <remarks>
    /// The Landing screen's subtitle ("2 recipes · 512x512") is recorded once, when the book is
    /// opened. A save can change it — a color save adds a layer, and a book opened with none showed
    /// "0 recipes" forever after — so the line has to be re-recorded against what is now on disk.
    ///
    /// <para>Here, at the composition root, for the same reason the loose-editor factory records its
    /// own open here: one rule in one place beats N callers each remembering, and it keeps
    /// <c>IRecentsService</c> out of the Explorer's constructor.</para>
    /// </remarks>
    private static IngredientEditorViewModel RememberOnSave(IServiceProvider sp, IngredientEditorViewModel editor)
    {
        var session = sp.GetRequiredService<ICookBookSession>();
        var recents = sp.GetRequiredService<IRecentsService>();
        editor.Viewer = sp.GetService<IViewerHost>();
        editor.Saved += book =>
        {
            if (session.SourcePath is { } path)
                recents.Add(new RecentItem(book.Manifest.Name, LandingViewModel.RecentMeta(book), path, false));
        };
        return editor;
    }

    /// <summary>Reads a downloaded Set under a busy card and opens it in the Set browser.</summary>
    private static async Task OpenDownloadedSet(IServiceProvider sp, string path)
    {
        var dialogs = sp.GetRequiredService<IDialogService>();
        var par = sp.GetRequiredService<IParallelismSetting>().Current;
        LoadedSet set;
        try
        {
            set = await BusyViewModel.RunAsync(dialogs, "Opening Set", "Unpacking…",
                (busy, ct) => SetReader.ReadCurrentAsync(path, ct), cancellable: true);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            await dialogs.ShowErrorAsync("Could not open the set", ErrorText.For(ex));
            return;
        }
        sp.GetRequiredService<INavigationService>().To(sp.GetRequiredService<Func<LoadedSet, SetBrowserViewModel>>()(set));
    }
}
