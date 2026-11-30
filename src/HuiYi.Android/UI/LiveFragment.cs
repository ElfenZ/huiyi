using Android;
using Android.Animation;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
using AndroidX.Core.Content;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Google.Android.Material.Dialog;
using Google.Android.Material.MaterialSwitch;
using Google.Android.Material.TextField;
using HuiYi.App.Core;
using HuiYi.App.Platform;
using HuiYi.Localization;
using HuiYi.Speech;
using Fragment = AndroidX.Fragment.App.Fragment;
using Uri = Android.Net.Uri;

namespace HuiYi.App.UI;

/// Meeting tab fragment hosting both the light pre-meeting Ready state and the dark live panel (#1B1E2B).
[Register("io.github.lingyichen.huiyi.UI.LiveFragment")]
public sealed class LiveFragment : Fragment
{
    private const string StateShowNotes = "live_show_notes";
    private const string PermPrefsName = "huiyi_permission_state";
    private const string KeyAskedRecordAudio = "asked_record_audio";
    private const string KeyAskedPostNotifications = "asked_post_notifications";

    private static readonly int ColorNightRaised = Color.Rgb(0x25, 0x29, 0x39);
    private static readonly int ColorNightPill = Color.Rgb(0x2C, 0x31, 0x48);
    private static readonly int ColorNightBorder = Color.Rgb(0x33, 0x38, 0x4C);
    private static readonly int ColorNightText = Color.Rgb(0xE8, 0xEA, 0xF2);
    private static readonly int ColorNightMuted = Color.Rgb(0x8E, 0x94, 0xA8);
    private static readonly int ColorPrimary = Color.Rgb(0x4F, 0x5B, 0xD5);
    private static readonly int ColorOnAir = Color.Rgb(0x22, 0xB0, 0x7D);
    private static readonly int ColorWarn = Color.Rgb(0xD9, 0x82, 0x2B);
    private static readonly int ColorSpeakerFallback = Color.Rgb(0x9A, 0xA1, 0xB2);

    private AndroidAppModel Model => HuiYiApplication.CurrentModel;

    private readonly Handler tickHandler = new(Looper.MainLooper!);
    private Java.Lang.Runnable? tickRunnable;
    private ObjectAnimator? dotAnimator;
    private ActivityResultLauncher? permissionLauncher;
    private AndroidX.AppCompat.App.AlertDialog? activeDialog;

    // Ready state views
    private View? readyView;
    private MaterialCardView? readyPostProcessCard;
    private TextView? readyPostProcessText;
    private View? readyModelDot;
    private TextView? readyModelStatus;
    private TextView? readyModelDetail;
    private MaterialButton? readyModelActionBtn;
    private TextView? readyTemplateLabel;
    private TextInputEditText? readyTemplateInput;
    private TextView? readyTemplateDesc;
    private TextView? readyTranslateTitle;
    private TextView? readyTranslateSub;
    private MaterialSwitch? readyTranslateSwitch;
    private MaterialButton? readyStartBtn;
    private TextView? readyPrivacyHint;

    // Active meeting views
    private View? activeView;
    private LinearLayout? liveOnAirPill;
    private View? liveDot;
    private TextView? liveStateText;
    private TextView? liveClockText;
    private LinearLayout? liveTranslatePill;
    private TextView? liveTranslateLabel;
    private MaterialSwitch? liveTranslateSwitch;
    private MaterialButton? liveStopBtn;
    private LinearLayout? liveMicSilencedBadge;
    private View? liveMicSilencedDot;
    private TextView? liveMicSilencedText;
    private LinearLayout? liveEndBanner;
    private TextView? liveEndBannerText;
    private MaterialButton? liveKeepGoingBtn;
    private MaterialButton? liveEndNowBtn;
    private LinearLayout? liveSubTabGroup;
    private TextView? liveTabLines;
    private TextView? liveTabNotes;
    private TextView? liveNotesStateText;
    private View? liveLinesPane;
    private RecyclerView? liveLinesRecycler;
    private LinearLayoutManager? linesLayoutManager;
    private LiveLineAdapter? linesAdapter;
    private TextView? liveLinesEmptyHint;
    private View? liveNotesPane;
    private LinearLayout? liveNotesContainer;
    private LinearLayout? liveDraftBar;
    private View? liveDraftDot;
    private TextView? liveDraftWho;
    private TextView? liveDraftSrc;
    private TextView? liveDraftDst;

    private bool showNotes;
    private bool updatingUi;
    private bool startingMeeting;
    private bool isStarted;
    private bool autoFollow = true;
    private int linesScrollState = RecyclerView.ScrollStateIdle;
    private MeetingEndWatch.Pending? pendingEnd;

    public override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState != null)
        {
            showNotes = savedInstanceState.GetBoolean(StateShowNotes, false);
        }

        permissionLauncher = RegisterForActivityResult(
            new ActivityResultContracts.RequestMultiplePermissions(),
            new PermissionResultCallback(this));
    }

    public override View? OnCreateView(LayoutInflater inflater, ViewGroup? container, Bundle? savedInstanceState) =>
        inflater.Inflate(Resource.Layout.fragment_live, container, false);

    public override void OnViewCreated(View view, Bundle? savedInstanceState)
    {
        base.OnViewCreated(view, savedInstanceState);
        BindViews(view);
        StyleDrawables();
        SetupRecycler();
        WireEvents();
    }

    public override void OnStart()
    {
        base.OnStart();
        isStarted = true;
        SubscribeEvents(true);
        SyncAll();
    }

    public override void OnResume()
    {
        base.OnResume();
        if (isStarted) SyncAll();
    }

    public override void OnStop()
    {
        isStarted = false;
        SubscribeEvents(false);
        StopTickAndPulse();
        base.OnStop();
    }

    public override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutBoolean(StateShowNotes, showNotes);
    }

    public override void OnDestroyView()
    {
        StopTickAndPulse();
        activeDialog?.Dismiss();
        activeDialog = null;

        readyView = null;
        readyPostProcessCard = null;
        readyPostProcessText = null;
        readyModelDot = null;
        readyModelStatus = null;
        readyModelDetail = null;
        readyModelActionBtn = null;
        readyTemplateLabel = null;
        readyTemplateInput = null;
        readyTemplateDesc = null;
        readyTranslateTitle = null;
        readyTranslateSub = null;
        readyTranslateSwitch = null;
        readyStartBtn = null;
        readyPrivacyHint = null;

        activeView = null;
        liveOnAirPill = null;
        liveDot = null;
        liveStateText = null;
        liveClockText = null;
        liveTranslatePill = null;
        liveTranslateLabel = null;
        liveTranslateSwitch = null;
        liveStopBtn = null;
        liveMicSilencedBadge = null;
        liveMicSilencedDot = null;
        liveMicSilencedText = null;
        liveEndBanner = null;
        liveEndBannerText = null;
        liveKeepGoingBtn = null;
        liveEndNowBtn = null;
        liveSubTabGroup = null;
        liveTabLines = null;
        liveTabNotes = null;
        liveNotesStateText = null;
        liveLinesPane = null;
        liveLinesRecycler = null;
        linesLayoutManager = null;
        linesAdapter = null;
        liveLinesEmptyHint = null;
        liveNotesPane = null;
        liveNotesContainer = null;
        liveDraftBar = null;
        liveDraftDot = null;
        liveDraftWho = null;
        liveDraftSrc = null;
        liveDraftDst = null;

        base.OnDestroyView();
    }

    public void RefreshLocalization()
    {
        if (!IsAdded || View == null) return;
        SyncAll();
    }

    private void BindViews(View root)
    {
        readyView = root.FindViewById<View>(Resource.Id.liveReadyView);
        readyPostProcessCard = root.FindViewById<MaterialCardView>(Resource.Id.readyPostProcessCard);
        readyPostProcessText = root.FindViewById<TextView>(Resource.Id.readyPostProcessText);
        readyModelDot = root.FindViewById<View>(Resource.Id.readyModelDot);
        readyModelStatus = root.FindViewById<TextView>(Resource.Id.readyModelStatus);
        readyModelDetail = root.FindViewById<TextView>(Resource.Id.readyModelDetail);
        readyModelActionBtn = root.FindViewById<MaterialButton>(Resource.Id.readyModelActionBtn);
        readyTemplateLabel = root.FindViewById<TextView>(Resource.Id.readyTemplateLabel);
        readyTemplateInput = root.FindViewById<TextInputEditText>(Resource.Id.readyTemplateInput);
        readyTemplateDesc = root.FindViewById<TextView>(Resource.Id.readyTemplateDesc);
        readyTranslateTitle = root.FindViewById<TextView>(Resource.Id.readyTranslateTitle);
        readyTranslateSub = root.FindViewById<TextView>(Resource.Id.readyTranslateSub);
        readyTranslateSwitch = root.FindViewById<MaterialSwitch>(Resource.Id.readyTranslateSwitch);
        readyStartBtn = root.FindViewById<MaterialButton>(Resource.Id.readyStartBtn);
        readyPrivacyHint = root.FindViewById<TextView>(Resource.Id.readyPrivacyHint);

        activeView = root.FindViewById<View>(Resource.Id.liveActiveView);
        liveOnAirPill = root.FindViewById<LinearLayout>(Resource.Id.liveOnAirPill);
        liveDot = root.FindViewById<View>(Resource.Id.liveDot);
        liveStateText = root.FindViewById<TextView>(Resource.Id.liveStateText);
        liveClockText = root.FindViewById<TextView>(Resource.Id.liveClockText);
        liveTranslatePill = root.FindViewById<LinearLayout>(Resource.Id.liveTranslatePill);
        liveTranslateLabel = root.FindViewById<TextView>(Resource.Id.liveTranslateLabel);
        liveTranslateSwitch = root.FindViewById<MaterialSwitch>(Resource.Id.liveTranslateSwitch);
        liveStopBtn = root.FindViewById<MaterialButton>(Resource.Id.liveStopBtn);
        liveMicSilencedBadge = root.FindViewById<LinearLayout>(Resource.Id.liveMicSilencedBadge);
        liveMicSilencedDot = root.FindViewById<View>(Resource.Id.liveMicSilencedDot);
        liveMicSilencedText = root.FindViewById<TextView>(Resource.Id.liveMicSilencedText);
        liveEndBanner = root.FindViewById<LinearLayout>(Resource.Id.liveEndBanner);
        liveEndBannerText = root.FindViewById<TextView>(Resource.Id.liveEndBannerText);
        liveKeepGoingBtn = root.FindViewById<MaterialButton>(Resource.Id.liveKeepGoingBtn);
        liveEndNowBtn = root.FindViewById<MaterialButton>(Resource.Id.liveEndNowBtn);
        liveSubTabGroup = root.FindViewById<LinearLayout>(Resource.Id.liveSubTabGroup);
        liveTabLines = root.FindViewById<TextView>(Resource.Id.liveTabLines);
        liveTabNotes = root.FindViewById<TextView>(Resource.Id.liveTabNotes);
        liveNotesStateText = root.FindViewById<TextView>(Resource.Id.liveNotesStateText);
        liveLinesPane = root.FindViewById<View>(Resource.Id.liveLinesPane);
        liveLinesRecycler = root.FindViewById<RecyclerView>(Resource.Id.liveLinesRecycler);
        liveLinesEmptyHint = root.FindViewById<TextView>(Resource.Id.liveLinesEmptyHint);
        liveNotesPane = root.FindViewById<View>(Resource.Id.liveNotesPane);
        liveNotesContainer = root.FindViewById<LinearLayout>(Resource.Id.liveNotesContainer);
        liveDraftBar = root.FindViewById<LinearLayout>(Resource.Id.liveDraftBar);
        liveDraftDot = root.FindViewById<View>(Resource.Id.liveDraftDot);
        liveDraftWho = root.FindViewById<TextView>(Resource.Id.liveDraftWho);
        liveDraftSrc = root.FindViewById<TextView>(Resource.Id.liveDraftSrc);
        liveDraftDst = root.FindViewById<TextView>(Resource.Id.liveDraftDst);
    }

    private void StyleDrawables()
    {
        var dp = Resources.DisplayMetrics!.Density;

        if (liveOnAirPill != null)
        {
            var bg = MakeRounded(Color.Rgb(0x24, 0x29, 0x3B), 17 * dp);
            bg.SetStroke((int)Math.Max(1, dp), Color.Rgb(0x32, 0x38, 0x4E));
            liveOnAirPill.Background = bg;
        }
        if (liveDot != null) liveDot.Background = MakeCircle(ColorOnAir);
        if (liveMicSilencedBadge != null)
        {
            var bg = MakeRounded(Color.Rgb(0x3A, 0x2F, 0x22), 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), Color.Rgb(0x5E, 0x48, 0x2C));
            liveMicSilencedBadge.Background = bg;
        }
        if (liveMicSilencedDot != null) liveMicSilencedDot.Background = MakeCircle(ColorWarn);
        if (liveEndBanner != null)
        {
            var bg = MakeRounded(Color.Rgb(0x3A, 0x2F, 0x22), 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), Color.Rgb(0x5E, 0x48, 0x2C));
            liveEndBanner.Background = bg;
        }
        if (liveSubTabGroup != null) liveSubTabGroup.Background = MakeRounded(ColorNightRaised, 10 * dp);
        if (liveDraftBar != null)
        {
            var bg = MakeRounded(ColorNightRaised, 12 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorNightBorder));
            liveDraftBar.Background = bg;
        }
        if (liveDraftDot != null) liveDraftDot.Background = MakeCircle(ColorOnAir);
        RenderTranslatePill();
    }

    private void SetupRecycler()
    {
        if (liveLinesRecycler == null) return;
        var ctx = RequireContext();
        linesLayoutManager = new LinearLayoutManager(ctx);
        linesAdapter = new LiveLineAdapter(OnSpeakerClicked, OnGlossaryLineClicked);
        liveLinesRecycler.SetLayoutManager(linesLayoutManager);
        liveLinesRecycler.SetAdapter(linesAdapter);
        if (liveLinesRecycler.GetItemAnimator() is SimpleItemAnimator animator)
        {
            animator.SupportsChangeAnimations = false;
        }
        liveLinesRecycler.AddOnScrollListener(new ScrollStateTracker(
            state =>
            {
                linesScrollState = state;
                if (state == RecyclerView.ScrollStateIdle) autoFollow = IsNearBottom();
            },
            (_, dy) =>
            {
                if (dy < 0 && linesScrollState == RecyclerView.ScrollStateDragging)
                    autoFollow = IsNearBottom();
                else if (dy > 0 && linesScrollState != RecyclerView.ScrollStateIdle && IsNearBottom())
                    autoFollow = true;
            }));
    }

    private void WireEvents()
    {
        if (readyModelActionBtn != null)
            readyModelActionBtn.Click += (_, _) => (Activity as MainActivity)?.OpenSetup();

        if (readyTemplateInput != null)
            readyTemplateInput.Click += (_, _) => ShowTemplatePicker();

        if (readyTranslateSwitch != null)
            readyTranslateSwitch.CheckedChange += (_, args) =>
            {
                if (!updatingUi) Model.SetTranslation(args.IsChecked);
            };

        if (readyStartBtn != null)
            readyStartBtn.Click += (_, _) => OnStartClicked();

        if (liveTranslatePill != null)
            liveTranslatePill.Click += (_, _) => Model.SetTranslation(!Model.Settings.TranslationOn);

        if (liveTranslateSwitch != null)
            liveTranslateSwitch.CheckedChange += (_, args) =>
            {
                if (!updatingUi) Model.SetTranslation(args.IsChecked);
            };

        if (liveStopBtn != null)
            liveStopBtn.Click += (_, _) => Model.StopMeeting(RequireContext());

        if (liveKeepGoingBtn != null)
            liveKeepGoingBtn.Click += (_, _) =>
            {
                Model.KeepGoing();
                pendingEnd = null;
                RenderEndBanner();
            };

        if (liveEndNowBtn != null)
            liveEndNowBtn.Click += (_, _) => Model.StopMeeting(RequireContext());

        if (liveTabLines != null)
            liveTabLines.Click += (_, _) => SelectSubTab(notes: false);

        if (liveTabNotes != null)
            liveTabNotes.Click += (_, _) => SelectSubTab(notes: true);
    }

    private void SubscribeEvents(bool subscribe)
    {
        if (subscribe)
        {
            L.Changed += OnLanguageChanged;
            Model.StateChanged += OnModelStateChanged;
            Model.Subtitle += OnSubtitle;
            Model.LineChanged += OnLineChanged;
            Model.Store.Changed += OnStoreChanged;
            Model.NotesChanged += OnNotesChanged;
            Model.EndPending += OnEndPending;
            Model.MicSilencedChanged += OnMicSilencedChanged;
            Model.Toast += OnModelToast;
        }
        else
        {
            L.Changed -= OnLanguageChanged;
            Model.StateChanged -= OnModelStateChanged;
            Model.Subtitle -= OnSubtitle;
            Model.LineChanged -= OnLineChanged;
            Model.Store.Changed -= OnStoreChanged;
            Model.NotesChanged -= OnNotesChanged;
            Model.EndPending -= OnEndPending;
            Model.MicSilencedChanged -= OnMicSilencedChanged;
            Model.Toast -= OnModelToast;
        }
    }

    private void OnLanguageChanged() => Model.Ui(() =>
    {
        if (isStarted) SyncAll();
    });

    private void OnModelStateChanged() => Model.Ui(() =>
    {
        if (!isStarted) return;
        if (Model.IsListening || !MeetingForegroundService.IsBusy)
        {
            startingMeeting = false;
        }
        SyncAll();
    });

    private void OnModelToast(string _) => Model.Ui(() =>
    {
        if (!isStarted) return;
        if (startingMeeting && !Model.IsListening && !MeetingForegroundService.IsBusy)
        {
            startingMeeting = false;
            RenderReadyState();
        }
    });

    private void OnSubtitle(MeetingController.Subtitle sub) => Model.Ui(() =>
    {
        if (!isStarted || !Model.IsListening) return;
        RenderDraftBar(sub);
    });

    private void OnLineChanged(string _) => Model.Ui(() =>
    {
        if (!isStarted || !Model.IsListening) return;
        SyncLines(scrollIfNearBottom: true);
    });

    private void OnStoreChanged() => Model.Ui(() =>
    {
        if (!isStarted || !IsAdded || View == null || !Model.IsListening) return;
        SyncLines(scrollIfNearBottom: false);
        RenderNotes();
    });

    private void OnNotesChanged() => Model.Ui(() =>
    {
        if (!isStarted) return;
        if (Model.IsListening) RenderNotes();
        else RenderReadyState();
    });

    private void OnEndPending(MeetingEndWatch.Pending? pending) => Model.Ui(() =>
    {
        if (!isStarted) return;
        pendingEnd = pending;
        RenderEndBanner();
    });

    private void OnMicSilencedChanged(bool _) => Model.Ui(() =>
    {
        if (!isStarted || !Model.IsListening) return;
        RenderMicSilenced();
    });

    private void SyncAll()
    {
        if (!IsAdded || View == null) return;

        var listening = Model.IsListening;
        if (listening) startingMeeting = false;
        else if (!MeetingForegroundService.IsBusy) startingMeeting = false;

        if (readyView != null) readyView.Visibility = listening ? ViewStates.Gone : ViewStates.Visible;
        if (activeView != null) activeView.Visibility = listening ? ViewStates.Visible : ViewStates.Gone;

        if (listening)
        {
            pendingEnd = Model.CurrentEndPending;
            RenderActiveState();
            StartTickAndPulse();
        }
        else
        {
            pendingEnd = null;
            autoFollow = true;
            StopTickAndPulse();
            RenderReadyState();
        }
    }

    // MARK: Ready State

    private void RenderReadyState()
    {
        if (!IsAdded || Context == null) return;

        var postProcessing = (Model.Meeting?.IsRedoing == true) || Model.Notes.IsBusy;
        if (readyPostProcessCard != null)
            readyPostProcessCard.Visibility = postProcessing ? ViewStates.Visible : ViewStates.Gone;
        if (readyPostProcessText != null)
            readyPostProcessText.Text = L.T("正在校对发言人与生成纪要…");

        var active = Model.ActiveAsrModel;
        var activeInfo = AsrModels.InfoOf(active);
        var ready = Model.ModelsReady;
        if (readyModelDot != null)
            readyModelDot.Background = MakeCircle(ready ? ColorOnAir : ColorWarn);
        if (readyModelStatus != null)
        {
            readyModelStatus.Text = ready ? L.T("✓ 模型已就绪") : L.T("尚未下载");
            readyModelStatus.SetTextColor(new Color(ready ? ColorOnAir : ColorWarn));
        }
        if (readyModelDetail != null)
        {
            readyModelDetail.Text = ready
                ? L.F("当前模型：{0}", L.T(activeInfo.NameKey))
                : L.F("约 {0:0} MB · 可随时在设置中切换或增删模型", Model.Models.TotalBytesFor(active) / 1_000_000.0);
        }
        if (readyModelActionBtn != null)
        {
            readyModelActionBtn.Text = L.T("下载本机语音模型");
            readyModelActionBtn.Visibility = ready ? ViewStates.Gone : ViewStates.Visible;
        }

        if (readyTemplateLabel != null) readyTemplateLabel.Text = L.T("默认模板");
        var tpl = NoteTemplates.Find(Model.Settings.DefaultTemplateId, Model.MyTemplates);
        if (readyTemplateInput != null)
            readyTemplateInput.Text = tpl.BuiltIn ? L.T(tpl.Name) : tpl.Name;
        if (readyTemplateDesc != null)
        {
            var desc = tpl.BuiltIn ? L.T(tpl.Description) : tpl.Description;
            readyTemplateDesc.Text = desc;
            readyTemplateDesc.Visibility = desc.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        }

        if (readyTranslateTitle != null) readyTranslateTitle.Text = L.T("翻译字幕");
        if (readyTranslateSub != null) readyTranslateSub.Text = L.T("把对方说的话实时翻译成你的语言");

        updatingUi = true;
        if (readyTranslateSwitch != null) readyTranslateSwitch.Checked = Model.Settings.TranslationOn;
        updatingUi = false;

        if (readyStartBtn != null)
        {
            readyStartBtn.Enabled = !startingMeeting;
            readyStartBtn.Text = startingMeeting ? L.T("正在加载模型…") : L.T("开始会议");
        }
        if (readyPrivacyHint != null)
            readyPrivacyHint.Text = L.T("会议实时字幕与纪要");
    }

    private void ShowTemplatePicker()
    {
        if (!IsAdded) return;
        var ctx = RequireContext();
        var templates = Model.Templates;
        if (templates.Count == 0) return;

        var names = templates.Select(t => t.BuiltIn ? L.T(t.Name) : t.Name).ToArray();
        var currentId = NoteTemplates.Find(Model.Settings.DefaultTemplateId, Model.MyTemplates).Id;
        var checkedIdx = -1;
        for (var i = 0; i < templates.Count; i++)
        {
            if (templates[i].Id == currentId)
            {
                checkedIdx = i;
                break;
            }
        }
        if (checkedIdx < 0) checkedIdx = 0;

        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.T("选择纪要模板"))!
            .SetSingleChoiceItems(names, checkedIdx, (sender, args) =>
            {
                if (args.Which >= 0 && args.Which < templates.Count)
                {
                    Model.Settings.DefaultTemplateId = templates[args.Which].Id;
                    Model.SaveSettings();
                    RenderReadyState();
                }
                (sender as AndroidX.AppCompat.App.AlertDialog)?.Dismiss();
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    private void OnStartClicked()
    {
        if (Model.IsListening || startingMeeting || !IsAdded) return;

        if (!Model.ModelsReady)
        {
            Model.Say(L.T("请先完成识别模型下载"));
            (Activity as MainActivity)?.OpenSetup();
            return;
        }

        var ctx = RequireContext();
        var hasAudio = ContextCompat.CheckSelfPermission(ctx, Manifest.Permission.RecordAudio) == Permission.Granted;
        var hasNotif = !OperatingSystem.IsAndroidVersionAtLeast(33) ||
            ContextCompat.CheckSelfPermission(ctx, Manifest.Permission.PostNotifications) == Permission.Granted;

        var prefs = ctx.GetSharedPreferences(PermPrefsName, FileCreationMode.Private)!;

        if (hasAudio)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && !hasNotif && !prefs.GetBoolean(KeyAskedPostNotifications, false))
            {
                prefs.Edit()!.PutBoolean(KeyAskedPostNotifications, true)!.Apply();
                permissionLauncher?.Launch(new[] { Manifest.Permission.PostNotifications });
                return;
            }
            BeginStartMeeting();
            return;
        }

        var askedAudioBefore = prefs.GetBoolean(KeyAskedRecordAudio, false);
        if (askedAudioBefore && !ShouldShowRequestPermissionRationale(Manifest.Permission.RecordAudio))
        {
            ShowPermissionSettingsDialog();
            return;
        }

        var toRequest = new List<string> { Manifest.Permission.RecordAudio };
        var editor = prefs.Edit()!.PutBoolean(KeyAskedRecordAudio, true)!;
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !hasNotif &&
            (!prefs.GetBoolean(KeyAskedPostNotifications, false) ||
            ShouldShowRequestPermissionRationale(Manifest.Permission.PostNotifications)))
        {
            toRequest.Add(Manifest.Permission.PostNotifications);
            editor.PutBoolean(KeyAskedPostNotifications, true);
        }
        editor.Apply();

        permissionLauncher?.Launch(toRequest.ToArray());
    }

    private void HandlePermissionResult()
    {
        if (!IsAdded || Context == null) return;
        var hasAudio = ContextCompat.CheckSelfPermission(Context, Manifest.Permission.RecordAudio) == Permission.Granted;
        if (hasAudio)
        {
            BeginStartMeeting();
            return;
        }

        if (!ShouldShowRequestPermissionRationale(Manifest.Permission.RecordAudio))
        {
            ShowPermissionSettingsDialog();
        }
        else
        {
            Model.Say(L.T("录制会议语音需要开启麦克风权限。"));
        }
    }

    private void ShowPermissionSettingsDialog()
    {
        if (!IsAdded) return;
        var ctx = RequireContext();
        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.T("需要麦克风权限"))!
            .SetMessage(L.T("录制会议语音需要开启麦克风权限，请在系统设置中允许后重试。"))!
            .SetPositiveButton(L.T("前往设置"), (_, _) => OpenAppSettings())!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    private void OpenAppSettings()
    {
        if (!IsAdded) return;
        var ctx = RequireContext();
        var intent = new Intent(global::Android.Provider.Settings.ActionApplicationDetailsSettings);
        intent.SetData(Uri.FromParts("package", ctx.PackageName, null));
        try { StartActivity(intent); }
        catch { }
    }

    private async void BeginStartMeeting()
    {
        if (!IsAdded || Context == null || Model.IsListening || startingMeeting) return;
        startingMeeting = true;
        RenderReadyState();

        try
        {
            await Model.StartMeeting(RequireContext());
            ScheduleStartWatchdog();
        }
        catch (Exception e)
        {
            Log.Debug($"live: start meeting failed ({e.GetType().Name})");
            startingMeeting = false;
            if (isStarted) RenderReadyState();
        }
    }

    private void ScheduleStartWatchdog()
    {
        tickHandler.PostDelayed(() =>
        {
            if (!isStarted || !startingMeeting) return;
            if (Model.IsListening)
            {
                startingMeeting = false;
                SyncAll();
            }
            else if (!MeetingForegroundService.IsBusy)
            {
                startingMeeting = false;
                RenderReadyState();
            }
            else
            {
                ScheduleStartWatchdog();
            }
        }, 400);
    }

    // MARK: Active Meeting State

    private void RenderActiveState()
    {
        if (!IsAdded || Context == null) return;

        if (liveStateText != null) liveStateText.Text = L.T("收听中");
        if (liveTranslateLabel != null) liveTranslateLabel.Text = L.T("翻译");
        if (liveStopBtn != null) liveStopBtn.Text = L.T("结束");
        if (liveKeepGoingBtn != null) liveKeepGoingBtn.Text = L.T("继续记录");
        if (liveEndNowBtn != null) liveEndNowBtn.Text = L.T("立即结束");
        if (liveTabLines != null) liveTabLines.Text = L.T("逐字稿");
        if (liveTabNotes != null) liveTabNotes.Text = L.T("纪要");
        if (liveLinesEmptyHint != null) liveLinesEmptyHint.Text = L.T("会议开始后，听到的对话会一句句出现在这里。");
        if (liveDraftWho != null) liveDraftWho.Text = L.T("正在说…");

        RenderTranslatePill();
        RenderClock();
        RenderMicSilenced();
        RenderEndBanner();
        SelectSubTab(showNotes);
        SyncLines(scrollIfNearBottom: true);
        RenderNotes();
        RenderDraftBar(Model.CurrentSubtitle ?? new MeetingController.Subtitle("", "", false));
    }

    private void RenderTranslatePill()
    {
        if (liveTranslatePill == null || liveTranslateLabel == null || !IsAdded) return;
        var dp = Resources.DisplayMetrics!.Density;
        var on = Model.Settings.TranslationOn;

        var bg = MakeRounded(Color.Rgb(0x24, 0x29, 0x3B), 17 * dp);
        bg.SetStroke((int)Math.Max(1, dp), Color.Rgb(0x32, 0x38, 0x4E));
        liveTranslatePill.Background = bg;

        liveTranslateLabel.SetTextColor(new Color(on ? ColorNightText : ColorNightMuted));

        if (liveTranslateSwitch != null)
        {
            updatingUi = true;
            liveTranslateSwitch.Checked = on;
            updatingUi = false;
        }
    }

    private void SelectSubTab(bool notes)
    {
        showNotes = notes;
        var dp = Resources.DisplayMetrics!.Density;

        if (liveTabLines != null)
        {
            liveTabLines.Background = !notes ? MakeRounded(ColorNightPill, 8 * dp) : null;
            liveTabLines.SetTextColor(new Color(!notes ? ColorNightText : ColorNightMuted));
        }
        if (liveTabNotes != null)
        {
            liveTabNotes.Background = notes ? MakeRounded(ColorNightPill, 8 * dp) : null;
            liveTabNotes.SetTextColor(new Color(notes ? ColorNightText : ColorNightMuted));
        }
        if (liveLinesPane != null) liveLinesPane.Visibility = notes ? ViewStates.Gone : ViewStates.Visible;
        if (liveNotesPane != null) liveNotesPane.Visibility = notes ? ViewStates.Visible : ViewStates.Gone;
    }

    private void RenderMicSilenced()
    {
        if (liveMicSilencedBadge == null || liveMicSilencedText == null) return;
        liveMicSilencedText.Text = L.T("麦克风被系统静音");
        liveMicSilencedBadge.Visibility = Model.IsMicSilenced ? ViewStates.Visible : ViewStates.Gone;
    }

    private void RenderEndBanner()
    {
        if (liveEndBanner == null || liveEndBannerText == null) return;
        if (pendingEnd == null)
        {
            liveEndBanner.Visibility = ViewStates.Gone;
            return;
        }

        var left = Math.Max(0, (int)(pendingEnd.Deadline - DateTime.Now).TotalSeconds);
        var why = pendingEnd.Reason is MeetingEndWatch.Reason.AppLeft a
            ? L.F("看起来 {0} 的会议已经结束", a.Name)
            : L.T("已经有一阵没人说话了");
        liveEndBannerText.Text = L.F("{0}，{1} 秒后自动结束本场记录。", why, left);
        liveEndBanner.Visibility = ViewStates.Visible;
    }

    private void RenderClock()
    {
        if (liveClockText == null) return;
        var session = Model.LiveSessionId is { } id ? Model.Store.Get(id) : null;
        var seconds = session != null
            ? Math.Max(0, (DateTime.UtcNow - session.StartedAt.ToUniversalTime()).TotalSeconds)
            : 0;
        liveClockText.Text = TranscriptExport.Clock(seconds);
    }

    private void RenderDraftBar(MeetingController.Subtitle sub)
    {
        if (liveDraftBar == null || liveDraftSrc == null || liveDraftDst == null) return;

        var wasNearBottom = autoFollow || IsNearBottom();
        var src = sub.Partial?.Trim() ?? "";
        var dst = Model.Settings.TranslationOn ? (sub.PartialTranslation?.Trim() ?? "") : "";
        var visible = sub.Live && (src.Length > 0 || dst.Length > 0);

        if (!visible)
        {
            liveDraftBar.Visibility = ViewStates.Gone;
            if (linesAdapter != null && liveLinesEmptyHint != null)
            {
                liveLinesEmptyHint.Visibility = linesAdapter.ItemCount == 0 ? ViewStates.Visible : ViewStates.Gone;
            }
            return;
        }

        liveDraftBar.Visibility = ViewStates.Visible;
        liveDraftSrc.Text = src;
        liveDraftSrc.Visibility = src.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        liveDraftDst.Text = dst;
        liveDraftDst.Visibility = dst.Length > 0 ? ViewStates.Visible : ViewStates.Gone;

        if (liveLinesEmptyHint != null) liveLinesEmptyHint.Visibility = ViewStates.Gone;
        if (wasNearBottom && linesAdapter is { ItemCount: > 0 } && liveLinesRecycler != null)
        {
            liveLinesRecycler.ScrollToPosition(linesAdapter.ItemCount - 1);
        }
    }

    private void SyncLines(bool scrollIfNearBottom)
    {
        if (linesAdapter == null || liveLinesRecycler == null || linesLayoutManager == null) return;

        var wasNearBottom = scrollIfNearBottom && (autoFollow || IsNearBottom());
        var prevCount = linesAdapter.ItemCount;

        var session = Model.LiveSessionId is { } id ? Model.Store.Snapshot(id) : null;
        var items = BuildLineItems(session);
        linesAdapter.Submit(items);

        var hasDraft = liveDraftBar?.Visibility == ViewStates.Visible;
        if (liveLinesEmptyHint != null)
        {
            liveLinesEmptyHint.Visibility = items.Count == 0 && !hasDraft ? ViewStates.Visible : ViewStates.Gone;
        }

        if (wasNearBottom && items.Count > 0 && items.Count >= prevCount)
        {
            liveLinesRecycler.ScrollToPosition(items.Count - 1);
        }
    }

    private List<LiveLineItem> BuildLineItems(Session? session)
    {
        if (session == null || session.Lines.Count == 0) return [];

        var numbers = SpeakerLabels.Numbers(session.Lines);
        var names = SpeakerLabels.Names(session);
        var displayMode = Model.SpeakerDisplayFor(session);
        var showDst = Model.Settings.TranslationOn;
        var localStart = session.StartedAt.ToLocalTime();

        var items = new List<LiveLineItem>(session.Lines.Count);
        foreach (var line in session.Lines)
        {
            var isMe = line.Speaker == "me";
            int? number = numbers.TryGetValue(line.Id, out var n) ? n : null;
            var hasName = !isMe && number is { } sp && names.ContainsKey(sp);
            var who = isMe
                ? L.T("我")
                : number is { } speaker
                    ? SpeakerLabels.Format(speaker, names.GetValueOrDefault(speaker), displayMode, num => L.F("发言人 {0}", num))
                    : L.T("发言人");
            var color = isMe
                ? ColorPrimary
                : number is { } num
                    ? LiveNotesViewBuilder.SpeakerColor(num)
                    : ColorSpeakerFallback;
            var renamable = !isMe && line.Voice != null && number != null;
            var dst = showDst ? (Model.Meeting?.Shown(line.Id) ?? line.Dst) : null;
            var fixes = line.Fixes;
            var fixesKey = fixes is { Count: > 0 }
                ? string.Join("|", fixes.Select(f => $"{f.From}>{f.To}"))
                : "";

            items.Add(new LiveLineItem(
                line.Id,
                NotesPrompt.ClockAt(localStart, line.T),
                who,
                color,
                isMe,
                line.Voice,
                number,
                hasName,
                renamable,
                line.Src,
                fixesKey,
                fixes,
                dst));
        }

        return items;
    }

    private bool IsNearBottom()
    {
        if (liveLinesRecycler == null || linesLayoutManager == null || linesAdapter == null) return true;
        if (linesScrollState != RecyclerView.ScrollStateIdle) return false;
        var count = linesAdapter.ItemCount;
        if (count == 0) return true;
        if (!liveLinesRecycler.CanScrollVertically(1)) return true;

        var lastVisible = linesLayoutManager.FindLastCompletelyVisibleItemPosition();
        if (lastVisible == RecyclerView.NoPosition)
            lastVisible = linesLayoutManager.FindLastVisibleItemPosition();
        return lastVisible >= count - 2;
    }

    private void RenderNotes()
    {
        if (!IsAdded || Context == null || liveNotesContainer == null) return;

        var n = Model.Notes;
        if (liveNotesStateText != null)
        {
            liveNotesStateText.Text = n.Status switch
            {
                NotesEngine.State.Updating => L.T("纪要整理中…"),
                NotesEngine.State.RateLimited => L.T("请求太多，稍后再试"),
                NotesEngine.State.InvalidKey => L.T("AI 服务的 key 不可用"),
                NotesEngine.State.Failed => L.T("纪要这次没刷新"),
                _ => "",
            };
        }

        var shownSession = n.ShownId is { } shown ? Model.Store.Snapshot(shown) : null;
        var startedAt = shownSession?.StartedAt ?? DateTime.UtcNow;
        var names = shownSession != null ? SpeakerLabels.Names(shownSession) : new Dictionary<int, string>();
        var localizeHeadings = Model.TemplateFor(shownSession).BuiltIn;

        LiveNotesViewBuilder.Populate(
            RequireContext(),
            liveNotesContainer,
            n.Notes,
            startedAt,
            names,
            localizeHeadings,
            Model.Ai.HasKey,
            Model.Settings.LiveNotes,
            Model.SpeakerDisplayFor(shownSession));
    }

    private void OnSpeakerClicked(LiveLineItem item)
    {
        if (!IsAdded || !item.Renamable || item.Voice is not int voice || item.SpeakerNumber is not int number)
            return;
        if (Model.LiveSessionId is not { } sessionId)
            return;

        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;

        var body = new LinearLayout(ctx) { Orientation = global::Android.Widget.Orientation.Vertical };
        body.SetPadding((int)(20 * dp), (int)(8 * dp), (int)(20 * dp), (int)(4 * dp));

        var inputLayout = new TextInputLayout(ctx)
        {
            Hint = L.T("例如：张三、Daniel"),
            BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline,
        };
        inputLayout.SetBoxCornerRadii(10 * dp, 10 * dp, 10 * dp, 10 * dp);

        var currentName = Model.Store.Snapshot(sessionId) is { } snap ? SpeakerLabels.NameOf(snap, voice) ?? "" : "";
        var input = new TextInputEditText(inputLayout.Context!)
        {
            Text = currentName,
            InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextVariationPersonName,
        };
        input.SetSingleLine(true);
        input.SetSelectAllOnFocus(true);
        inputLayout.AddView(input);
        body.AddView(inputLayout);

        var helper = new TextView(ctx)
        {
            Text = L.T("这场会议里这个人说的话都会显示这个名字，纪要里也会用它。")
                + " " + L.T("输入与已有发言人相同的名字会自动合并。"),
            TextSize = 12.5f,
        };
        helper.SetTextColor(Color.ParseColor("#646B80"));
        helper.SetLineSpacing(0f, 1.3f);
        helper.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(8 * dp),
        };
        body.AddView(helper);

        activeDialog?.Dismiss();
        var builder = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.F("给「发言人 {0}」起个名字", number))!
            .SetView(body)!
            .SetPositiveButton(L.T("保存"), (_, _) =>
            {
                var name = input.Text?.Trim() ?? "";
                Model.RenameVoice(sessionId, voice, name);
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!;

        if (item.HasName)
        {
            builder.SetNeutralButton(L.F("恢复为发言人 {0}", number), (_, _) =>
                Model.RenameVoice(sessionId, voice, ""));
        }

        activeDialog = builder.Show();
    }

    private void OnGlossaryLineClicked(string summary)
    {
        if (!IsAdded || string.IsNullOrEmpty(summary)) return;
        Model.Say(summary);
    }

    private void StartTickAndPulse()
    {
        if (tickRunnable == null)
        {
            tickRunnable = new Java.Lang.Runnable(() =>
            {
                if (!isStarted || !Model.IsListening) return;
                RenderClock();
                if (pendingEnd != null) RenderEndBanner();
                tickHandler.PostDelayed(tickRunnable!, 1000);
            });
            tickHandler.PostDelayed(tickRunnable, 1000);
        }

        if (liveDot != null && dotAnimator == null)
        {
            dotAnimator = ObjectAnimator.OfFloat(liveDot, "alpha", 1f, 0.28f)!;
            dotAnimator.SetDuration(900);
            dotAnimator.RepeatMode = ValueAnimatorRepeatMode.Reverse;
            dotAnimator.RepeatCount = ValueAnimator.Infinite;
            dotAnimator.Start();
        }
    }

    private void StopTickAndPulse()
    {
        if (tickRunnable != null)
        {
            tickHandler.RemoveCallbacks(tickRunnable);
            tickRunnable.Dispose();
            tickRunnable = null;
        }

        if (dotAnimator != null)
        {
            dotAnimator.Cancel();
            dotAnimator.Dispose();
            dotAnimator = null;
        }

        if (liveDot != null) liveDot.Alpha = 1f;
    }

    private static GradientDrawable MakeRounded(int color, float radiusPx)
    {
        var d = new GradientDrawable();
        d.SetColor(color);
        d.SetCornerRadius(radiusPx);
        return d;
    }

    private static GradientDrawable MakeCircle(int color)
    {
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Oval);
        d.SetColor(color);
        return d;
    }

    // MARK: Inner Types

    private sealed record LiveLineItem(
        string Id,
        string Time,
        string Who,
        int SpeakerColor,
        bool IsMe,
        int? Voice,
        int? SpeakerNumber,
        bool HasName,
        bool Renamable,
        string Src,
        string FixesKey,
        IReadOnlyList<LineFix>? Fixes,
        string? Dst)
    {
        public bool Equals(LiveLineItem? other)
        {
            if (other is null) return false;
            return Id == other.Id
                && Time == other.Time
                && Who == other.Who
                && SpeakerColor == other.SpeakerColor
                && IsMe == other.IsMe
                && Voice == other.Voice
                && SpeakerNumber == other.SpeakerNumber
                && HasName == other.HasName
                && Renamable == other.Renamable
                && Src == other.Src
                && FixesKey == other.FixesKey
                && Dst == other.Dst;
        }

        public override int GetHashCode() => HashCode.Combine(Id, Time, Who, SpeakerColor, Src, FixesKey, Dst);
    }

    private sealed class LiveLineAdapter(
        Action<LiveLineItem> onSpeakerClick,
        Action<string> onGlossaryClick) : RecyclerView.Adapter
    {
        private List<LiveLineItem> items = [];

        public override int ItemCount => items.Count;

        public void Submit(List<LiveLineItem> next)
        {
            var diff = DiffUtil.CalculateDiff(new LineDiffCallback(items, next));
            items = next;
            diff.DispatchUpdatesTo(this);
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_live_line, parent, false)!;
            return new LineViewHolder(view, pos =>
            {
                if (pos >= 0 && pos < items.Count) onSpeakerClick(items[pos]);
            }, onGlossaryClick);
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is LineViewHolder vh && position >= 0 && position < items.Count)
            {
                vh.Bind(items[position]);
            }
        }

        private sealed class LineViewHolder : RecyclerView.ViewHolder
        {
            private readonly View accentBar;
            private readonly LinearLayout speakerPill;
            private readonly TextView speakerText;
            private readonly TextView speakerEditMark;
            private readonly TextView timeText;
            private readonly GlossaryTextView srcText;
            private readonly TextView dstText;

            public LineViewHolder(View itemView, Action<int> onSpeakerPosClick, Action<string> onGlossaryClick)
                : base(itemView)
            {
                accentBar = itemView.FindViewById<View>(Resource.Id.lineAccentBar)!;
                speakerPill = itemView.FindViewById<LinearLayout>(Resource.Id.lineSpeakerPill)!;
                speakerText = itemView.FindViewById<TextView>(Resource.Id.lineSpeakerText)!;
                speakerEditMark = itemView.FindViewById<TextView>(Resource.Id.lineSpeakerEditMark)!;
                timeText = itemView.FindViewById<TextView>(Resource.Id.lineTimeText)!;
                srcText = itemView.FindViewById<GlossaryTextView>(Resource.Id.lineSrcText)!;
                dstText = itemView.FindViewById<TextView>(Resource.Id.lineDstText)!;

                speakerPill.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onSpeakerPosClick(pos);
                };

                srcText.Click += (_, _) =>
                {
                    if (!string.IsNullOrEmpty(srcText.FixesSummary))
                        onGlossaryClick(srcText.FixesSummary!);
                };
            }

            public void Bind(LiveLineItem item)
            {
                var dp = ItemView.Resources!.DisplayMetrics!.Density;
                var speakerColor = new Color(item.SpeakerColor);

                var barBg = MakeRounded(item.SpeakerColor, 2 * dp);
                accentBar.Background = barBg;

                var pillWash = Color.Argb(0x28, speakerColor.R, speakerColor.G, speakerColor.B);
                speakerPill.Background = MakeRounded(pillWash, 9 * dp);
                speakerPill.Clickable = item.Renamable;
                speakerPill.Focusable = item.Renamable;

                speakerText.Text = item.Who;
                speakerText.SetTextColor(speakerColor);

                speakerEditMark.Visibility = item.Renamable ? ViewStates.Visible : ViewStates.Gone;
                speakerEditMark.SetTextColor(speakerColor);

                timeText.Text = item.Time;

                srcText.SetTranscriptText(item.Src, item.Fixes);
                var hasFixes = !string.IsNullOrEmpty(srcText.FixesSummary);
                srcText.Clickable = hasFixes;
                srcText.Focusable = hasFixes;

                var hasDst = !string.IsNullOrEmpty(item.Dst);
                srcText.SetTextColor(hasDst ? Color.Rgb(0xD8, 0xDC, 0xE8) : Color.Rgb(0xF2, 0xF3, 0xF8));
                srcText.TextSize = hasDst ? 14.5f : 15f;

                if (hasDst)
                {
                    dstText.Text = item.Dst;
                    dstText.Visibility = ViewStates.Visible;
                }
                else
                {
                    dstText.Text = "";
                    dstText.Visibility = ViewStates.Gone;
                }
            }
        }

        private sealed class LineDiffCallback(List<LiveLineItem> oldList, List<LiveLineItem> newList)
            : DiffUtil.Callback
        {
            public override int OldListSize => oldList.Count;
            public override int NewListSize => newList.Count;

            public override bool AreItemsTheSame(int oldItemPosition, int newItemPosition) =>
                oldList[oldItemPosition].Id == newList[newItemPosition].Id;

            public override bool AreContentsTheSame(int oldItemPosition, int newItemPosition) =>
                oldList[oldItemPosition].Equals(newList[newItemPosition]);
        }
    }

    private sealed class ScrollStateTracker(Action<int> onChanged, Action<int, int> onScrolled) : RecyclerView.OnScrollListener
    {
        public override void OnScrollStateChanged(RecyclerView recyclerView, int newState)
        {
            base.OnScrollStateChanged(recyclerView, newState);
            onChanged(newState);
        }

        public override void OnScrolled(RecyclerView recyclerView, int dx, int dy)
        {
            base.OnScrolled(recyclerView, dx, dy);
            onScrolled(dx, dy);
        }
    }

    private sealed class PermissionResultCallback(LiveFragment owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result) => owner.HandlePermissionResult();
    }
}
