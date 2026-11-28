using System.Globalization;
using Android.OS;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App.Core;

/// Product identity shared across Android UI surfaces.
public static class Brand
{
    public static string Name => L.Language.StartsWith("zh") ? L.T("会译") : "HuiYi";
    public static string Tagline => L.T("会议实时字幕与纪要");
}

/// Coordinates HuiYi.Core engines on Android and marshals worker-thread events onto the main Looper.
public sealed class AndroidAppModel
{
    public AppSettings Settings { get; }
    public SessionStore Store { get; }
    public AiClient Ai { get; }
    public ModelStore Models { get; }
    public TranslationService Translator { get; }
    public NotesEngine Notes { get; }
    public Glossary Glossary { get; }
    public List<NoteTemplate> MyTemplates { get; }

    public IReadOnlyList<NoteTemplate> Templates => NoteTemplates.All(MyTemplates);

    public NoteTemplate TemplateFor(Session? s) =>
        NoteTemplates.Find(s?.TemplateId ?? Settings.DefaultTemplateId, MyTemplates);

    public bool IsListening { get; private set; }
    public string? LiveSessionId { get; private set; }

    public event Action? StateChanged;
#pragma warning disable CS0067 // Raised once MeetingController is wired in Plan 02.
    public event Action<MeetingController.Subtitle>? Subtitle;
    public event Action<string>? LineChanged;
    public event Action<MeetingEndWatch.Pending?>? EndPending;
#pragma warning restore CS0067
    public event Action? NotesChanged;
    public event Action<string>? Toast;

    private readonly Handler mainHandler = new(Looper.MainLooper!);

    public AndroidAppModel()
    {
        Settings = AppSettings.Load();
        L.SetLanguage(L.Resolve(Settings.UiLanguage, SystemLanguages().FirstOrDefault()));

        Store = new SessionStore();
        Models = new ModelStore();
        Ai = new AiClient { Provider = Settings.ActiveProvider };
        Ai.Refresh();

        Translator = new TranslationService(Ai);
        MyTemplates = NoteTemplates.LoadMine();
        Glossary = new Glossary();
        Notes = new NotesEngine(Ai, Store)
        {
            Template = TemplateFor,
            Terms = Glossary,
            Live = () => Settings.LiveNotes,
        };

        Translator.Terms = Glossary;
        Translator.Machine = () => Settings.MachineTranslator;
        Glossary.CurrentTemplate = () => LiveSessionId is { } live
            ? TemplateFor(Store.Get(live)).Id
            : Settings.DefaultTemplateId;

        Ai.Changed += () => Ui(() => StateChanged?.Invoke());
        Notes.Changed += () => Ui(() => NotesChanged?.Invoke());
        Translator.MachineLimited += id => Ui(() =>
        {
            var who = MachineTranslators.ById(id) is { } e ? L.T(e.Name) : L.T("免费翻译");
            Toast?.Invoke(Ai.Usable
                ? L.F("{0}暂时连不上，正在说的话先不翻译，整句译文由 {1} 提供", who, Ai.Current?.Name)
                : L.F("{0}暂时连不上，字幕先只显示原文。可以在「设置 › 字幕」换一个翻译源", who));
        });

        if (Ai.State == AiClient.KeyState.Unchecked) _ = Ai.Check();
    }

    public void Ui(Action action)
    {
        if (Looper.MainLooper?.IsCurrentThread == true) action();
        else mainHandler.Post(action);
    }

    public static IReadOnlyList<string> SystemLanguages()
    {
        try
        {
            var list = LocaleList.Default;
            if (list != null && list.Size() > 0)
            {
                var languages = new List<string>(list.Size());
                for (var i = 0; i < list.Size(); i++)
                {
                    var tag = list.Get(i)?.ToLanguageTag();
                    if (!string.IsNullOrWhiteSpace(tag)) languages.Add(tag!);
                }
                if (languages.Count > 0) return languages;
            }
        }
        catch
        {
            // Fall back to .NET UI culture when LocaleList is unavailable.
        }
        return [CultureInfo.CurrentUICulture.Name];
    }

    public void SaveTemplates()
    {
        NoteTemplates.SaveMine(MyTemplates);
        if (Templates.All(t => t.Id != Settings.DefaultTemplateId))
        {
            Settings.DefaultTemplateId = NoteTemplates.DefaultId;
            Settings.Save();
        }
        StateChanged?.Invoke();
    }

    public void SaveSettings()
    {
        Settings.Save();
        StateChanged?.Invoke();
    }

    /// Hook reserved for releasing cached ONNX engines on OnTrimMemory when idle (Plan 02).
    public void ReleaseIdleModels()
    {
        if (IsListening) return;
        Log.Debug("app: memory trim requested while idle");
    }

    public void Shutdown()
    {
        Store.Flush();
    }
}
