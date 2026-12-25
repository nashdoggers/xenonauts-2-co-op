// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Reflection;
using Artitas;
using Artitas.Core.Utils;
using Common.Content;
using Common.FSM.Events;
using Common.Scripts;
using HarmonyLib;
using UnityEngine;
using Xenonauts.Common.GameOvers;
using Xenonauts.Strategy.Factories;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI.Parameters;
using X2Coop.Net;
using X2Coop.Session;
using States = Xenonauts.Strategy.Systems.StrategyUIStates;
using Triggers = Xenonauts.Strategy.Systems.StrategyUITriggers;
using Words = global::Strategy.UI.Elements.GenericModalElement.Parameters;
using Picture = global::Strategy.UI.Elements.DetailedModalElement.Parameters;
using Intro = global::Strategy.UI.Elements.StrategyIntroElement;

namespace X2Coop.Mirror
{
    /// <summary>
    /// Campaign popups and the end of the campaign, told to the guest by the host.
    ///
    /// The guest used to open these from what it saw arriving, which worked only when everything a
    /// popup needs came in one piece, and never for what the host's game decides by itself. Now the
    /// host says "this popup opened here" and the guest opens the same one. Its own copies of these
    /// kinds are dropped (<see cref="Drop"/>), so nothing shows twice. A popup the guest player opens
    /// with a click is still theirs.
    ///
    /// The guest gets words, never actions: the only button is OK. Closing on its own once the host
    /// has moved on, and everything a guest may not click, stays with <see cref="GuestScreens"/>.
    /// A guest without a live map is told nothing; what is still open on the host follows when the
    /// map is up.
    ///
    /// The end of the campaign: the guest plays the game's own closing screens, or gets a box with
    /// the same words when its world has none. From there it goes to the main menu and the session
    /// is over for it, with its own saves open again.
    /// </summary>
    internal static class PopupLink
    {
        private const float WaitSeconds = 15f; // for the mission a popup is about
        private const int MostWaiting = 8;
        private const int MostRecent = 12;
        private static Runtime.Runner _runner;

        // ------------------------------------------------------------------ setup

        internal static void Apply(Harmony patcher)
        {
            On(patcher, AccessTools.DeclaredMethod(typeof(GameOverSystem), "TryStartGameOver"), nameof(EndPrefix), nameof(EndPostfix));
            On(patcher, AccessTools.DeclaredMethod(typeof(StrategyUISystem), "OnEnterStateListener"), null, nameof(EnterPostfix));
            On(patcher, AccessTools.DeclaredMethod(typeof(Intro), "OnNextClicked"), nameof(IntroNextPrefix), null);
        }

        private static void On(Harmony patcher, MethodInfo target, string prefix, string postfix)
        {
            try
            {
                if (target == null) { Log.Warn("popup: method missing for " + (prefix ?? postfix)); return; }
                patcher.Patch(target, prefix == null ? null : new HarmonyMethod(typeof(PopupLink), prefix),
                    postfix == null ? null : new HarmonyMethod(typeof(PopupLink), postfix));
                Log.Info("popup: patch-applied " + target.DeclaringType.Name + "." + target.Name);
            }
            catch (Exception ex) { Log.Exception("popup patch " + (prefix ?? postfix), ex); }
        }

        /// <summary>The guest's session is over.</summary>
        internal static void Reset()
        {
            Queue.Clear();
            Shown.Clear();
            _over = null;
            _overNumber = 0;
            _stage = Stage.Waiting;
        }

        internal static void Tick(Runtime.Runner runner)
        {
            _runner = runner;
            if (Recent.Count + Told.Count > 0 && ScreenGuard.StrategyWorld == null) { LetGo(); }
            NetTransport t = runner.Transport;
            if (t == null) { return; }
            if (t.CurrentRole == NetTransport.Role.Host)
            {
                if (Input.anyKeyDown || Input.GetMouseButtonUp(0) || Input.GetMouseButtonUp(1)) { _clicked = Time.realtimeSinceStartup; }
            }
            else if (_over != null) { EndTick(); }
            else if (Queue.Count > 0) { ShowTick(); }
        }

        // ------------------------------------------------------------------ what a popup is

        private sealed class Popup { public int Number; public States State; public object About; public World World; }

        private static object _open; // what the popup on screen was opened with

        /// <summary>The campaign is closed. A popup's subject would keep all of it in memory.</summary>
        private static void LetGo()
        {
            Recent.Clear();
            Told.Clear();
            _toldWorld = null;
            _open = null;
            if (_endWorld != null && _endWorld.Disposed) { _endWorld = null; _end = null; }
        }

        // The game calls this right after the screen opened, so not when opening it threw.
        private static void EnterPostfix(object __2)
        {
            if (__2 == null) { return; }
            _open = __2;
            foreach (KeyValuePair<int, Popup> p in Shown)
            {
                if (ReferenceEquals(p.Value.About, __2)) { Log.Info("popup: on screen no=" + p.Key + " as " + p.Value.State); }
            }
        }

        /// <summary>Two popups with the same key say the same thing. Null: not one of ours.</summary>
        private static string Key(States state, object about)
        {
            switch (state)
            {
                case States.Generic:
                    var w = about as Words;
                    return w != null && OnlyOk(w) ? "w" + w.Title + "\n" + w.Description : null;
                case States.Detailed:
                    var d = about as Picture;
                    return d != null ? "d" + d.Title + "\n" + d.Description : null;
                case States.StrategyIntro:
                    return "i";
                case States.GroundMissionInfoAny:
                    var a = about as ActivityUIParameters;
                    return a != null && a.Activity != null ? "m" + a.Activity.ID : null;
                default:
                    return null;
            }
        }

        /// <summary>A question belongs to the player it was put to. One OK that does nothing is a message.</summary>
        private static bool OnlyOk(Words w)
        {
            if (w.Callbacks == null || w.Callbacks.Count != 1) { return false; }
            foreach (IDialogCallback c in w.Callbacks.Values)
            {
                var plain = c as DialogCallback;
                if (plain == null || plain.Callback != null) { return false; }
            }
            return true;
        }

        private static object About(TriggerCommand<Triggers> command, out States state)
        {
            object[] p = (command as IParameterizedTriggerCommand)?.Parameters;
            bool popup = command != null && command.Trigger == Triggers.ShowModal && p != null && p.Length > 1 && p[1] is States;
            state = popup ? (States)p[1] : States.Setup;
            return popup ? p[0] : null;
        }

        /// <summary>On screen now, or waiting its turn.</summary>
        private static bool IsOpen(World world, States state, object about)
        {
            StrategyUISystem ui = world != null && !world.Disposed ? world.GetSystem<StrategyUISystem>() : null;
            string key = Key(state, about);
            if (ui == null || key == null) { return false; }
            if (GuestScreens.Current(ui) == state && Key(state, _open) == key) { return true; }
            foreach (List<TriggerCommand<Triggers>> frame in GuestScreens.Frames(ui))
            {
                foreach (TriggerCommand<Triggers> c in frame)
                {
                    States s;
                    object queued = About(c, out s);
                    if (s == state && Key(s, queued) == key) { return true; }
                }
            }
            return false;
        }

        // ------------------------------------------------------------------ host

        private static readonly List<Popup> Recent = new List<Popup>();
        /// <summary>Missions the guest knows of, and the stage it was told about (-1: it was there when the guest came).</summary>
        private static readonly Dictionary<int, int> Told = new Dictionary<int, int>();
        private static World _toldWorld, _endWorld;
        private static CampaignEndMsg _end;
        // Starts anywhere: a host that was started again must not reuse numbers a waiting guest has already seen.
        private static int _number = new System.Random().Next(1, 1 << 30);
        private static float _clicked = -10f;

        /// <summary>UIPickGate: the host's own game is about to open something.</summary>
        internal static void HostSaw(TriggerCommand<Triggers> command)
        {
            States state;
            object about = About(command, out state);
            World world = ScreenGuard.StrategyWorld;
            if (about == null || world == null) { return; }
            if (state == States.GeoBaseDefence)
            {
                // The window is the host's. The same one opens when the air defences have shot the ship down.
                if (GuestThere && !MirrorState.HostJoinFreeze)
                {
                    Send(new ShowPopupMsg { Number = ++_number, Kind = PopupKind.Text, Title = BaseTitle, Text = BaseText });
                }
                return;
            }
            if (Key(state, about) == null) { return; }
            var popup = new Popup { Number = ++_number, State = state, About = about, World = world };
            Recent.Add(popup);
            if (Recent.Count > MostRecent) { Recent.RemoveAt(0); }
            if (!GuestThere || MirrorState.HostJoinFreeze) { return; }
            if (state == States.GroundMissionInfoAny && !News(world, ((ActivityUIParameters)about).Activity)) { return; }
            Send(popup);
        }

        private const string BaseTitle = "Aliens at one of your bases";
        private const string BaseText = "An alien ship has reached one of your bases. Your friend sees the air defence report and decides what happens next. "
            + "If the ship got through, a base with no soldiers is lost.";

        /// <summary>The game opens this window for a new mission and for a click on its icon. Only the first is news.</summary>
        private static bool News(World world, Entity step)
        {
            if (!ReferenceEquals(world, _toldWorld)) { Told.Clear(); _toldWorld = world; }
            if (!step.HasActivityController()) { return false; }
            Entity mission = step.ActivityController().Value;
            if (mission == null) { return false; }
            int last;
            bool known = Told.TryGetValue(mission.ID, out last);
            if (known && (last == step.ID || Time.realtimeSinceStartup - _clicked < 0.5f)) { return false; }
            Told[mission.ID] = step.ID;
            return true;
        }

        /// <summary>SessionHost: the guest's map is live, for the first time or again.</summary>
        internal static void HostReady()
        {
            try
            {
                World world = ScreenGuard.StrategyWorld;
                if (world != null)
                {
                    if (!ReferenceEquals(world, _toldWorld)) { Told.Clear(); _toldWorld = world; }
                    foreach (Entity m in world.FindAllEntitiesMatching(StrategyArchetypes.Mission))
                    {
                        if (!Told.ContainsKey(m.ID)) { Told[m.ID] = -1; }
                    }
                    foreach (Popup p in Recent.ToArray())
                    {
                        if (!ReferenceEquals(p.World, world) || !IsOpen(world, p.State, p.About)) { continue; }
                        if (p.State == States.GroundMissionInfoAny) { News(world, ((ActivityUIParameters)p.About).Activity); }
                        Send(p);
                    }
                }
                if (_end != null && _endWorld != null && !_endWorld.Disposed) { Send(_end); }
            }
            catch (Exception ex) { Log.Exception("popup guest-ready", ex); }
        }

        private static bool GuestThere
        {
            get
            {
                return _runner != null && _runner.Transport != null
                    && _runner.Transport.CurrentRole == NetTransport.Role.Host && SessionHost.GuestPeerId >= 0;
            }
        }

        private static void Send(Popup p)
        {
            var m = new ShowPopupMsg { Number = p.Number };
            switch (p.State)
            {
                case States.Generic:
                    var w = (Words)p.About;
                    m.Kind = PopupKind.Text;
                    m.Interrupt = w.InterruptTime;
                    m.Title = Title(w.Title);
                    m.Text = ShowPopupMsg.Cut(w.Description, ShowPopupMsg.MaxTextBytes);
                    break;
                case States.Detailed:
                    var d = (Picture)p.About;
                    m.Kind = PopupKind.Picture;
                    m.Interrupt = d.InterruptTime;
                    m.Title = Title(d.Title);
                    m.Heading = Title(d.Heading);
                    m.SubHeading = Title(d.SubHeading);
                    m.Text = ShowPopupMsg.Cut(d.Description, ShowPopupMsg.MaxTextBytes);
                    PutPortrait(m, d.Portrait);
                    break;
                case States.StrategyIntro:
                    m.Kind = PopupKind.Intro;
                    break;
                default:
                    var a = (ActivityUIParameters)p.About;
                    m.Kind = PopupKind.Mission;
                    m.Interrupt = a.InterruptTime;
                    m.Entity = a.Activity.ID;
                    break;
            }
            if (Send(m)) { Log.Info("popup: told the guest, no=" + m.Number + " " + m.Kind + (m.Kind == PopupKind.Mission ? " e=" + m.Entity : "")); }
        }

        private static bool Send(NetMessage m)
        {
            if (!GuestThere) { return false; }
            m.SessionId = _runner.SessionId;
            byte[] wire = MsgCodec.Encode(m);
            return wire != null && _runner.Transport.Send(SessionHost.GuestPeerId, MsgCodec.ChannelFor(m.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(m.Type));
        }

        private static string Title(string text) { return ShowPopupMsg.Cut(text, ShowPopupMsg.MaxTitleBytes); }

        private static readonly FieldInfo PathOf = AccessTools.Field(typeof(Common.Content.Descriptors.AssetDescriptor), "assetPath");

        // Only the path inside the game's content, never where the game is installed.
        private static void PutPortrait(ShowPopupMsg m, object portrait)
        {
            try
            {
                var asset = (portrait as IAssetReference)?.Descriptor as Common.Content.Descriptors.AssetDescriptor;
                var path = asset != null && PathOf != null ? PathOf.GetValue(asset) as Common.Content.DataStructures.AssetPath : null;
                if (path == null || !ShowPopupMsg.SafePath(path.relativePath)) { Log.Info("popup: no portrait to send"); return; }
                m.Portrait = path.relativePath;
                m.Screen = path.screen is Xenonauts.GameScreens ? (byte)((int)(Xenonauts.GameScreens)path.screen + 1) : (byte)0;
            }
            catch (Exception ex) { Log.Exception("popup portrait", ex); }
        }

        // ------------------------------------------------------------------ guest: popups

        private sealed class Wait { public ShowPopupMsg Msg; public float Since; }
        private static readonly List<Wait> Queue = new List<Wait>();
        private static readonly Dictionary<int, Popup> Shown = new Dictionary<int, Popup>();

        /// <summary>The popup being opened right now is the host's.</summary>
        internal static bool Showing { get; private set; }

        /// <summary>The guest's own copy of a popup the host tells it about.</summary>
        internal static bool Drop(States state, object about, bool local)
        {
            if (state == States.StrategyIntro || Key(state, about) == null) { return false; }
            return !local || IsOpen(SaveReceiver.MirrorWorld, state, about);
        }

        internal static void OnPopup(ShowPopupMsg m)
        {
            if (!MirrorState.Active) { Log.Info("popup: no=" + m.Number + " " + m.Kind + " not shown, no live map"); return; }
            if (Shown.ContainsKey(m.Number) || _over != null) { return; }
            if (Queue.Count >= MostWaiting) { Log.Info("popup: no=" + Queue[0].Msg.Number + " dropped, too many waiting"); Queue.RemoveAt(0); }
            Queue.Add(new Wait { Msg = m, Since = Time.realtimeSinceStartup });
        }

        /// <summary>
        /// A fresh copy of the map is coming. A popup still open goes with the old one, so the host
        /// may announce it again.
        /// </summary>
        internal static void NoteNewSave()
        {
            Queue.Clear();
            World world = SaveReceiver.MirrorWorld;
            var again = new List<int>();
            foreach (Popup p in Shown.Values) { if (IsOpen(world, p.State, p.About)) { again.Add(p.Number); } }
            foreach (int n in again) { Shown.Remove(n); }
            foreach (Popup p in Shown.Values) { p.World = null; p.About = null; }
            _open = null;
        }

        private static void ShowTick()
        {
            if (!MirrorState.Active) { Queue.Clear(); return; }
            World world = SaveReceiver.MirrorWorld;
            if (world == null || world.IsMutationDelayed()) { return; }
            StrategyUISystem ui = world.GetSystem<StrategyUISystem>();
            float now = Time.realtimeSinceStartup;
            foreach (Wait q in Queue.ToArray())
            {
                if (ui != null && Show(world, q)) { Queue.Remove(q); }
                else if (now - q.Since > WaitSeconds)
                {
                    Queue.Remove(q);
                    Log.Info("popup: no=" + q.Msg.Number + " " + q.Msg.Kind + " not shown, its subject never came");
                }
            }
        }

        private static bool Show(World world, Wait q)
        {
            ShowPopupMsg m = q.Msg;
            var p = new Popup { Number = m.Number, World = world, State = States.Generic };
            switch (m.Kind)
            {
                case PopupKind.Mission:
                    Entity step = Find(world, m.Entity);
                    if (step == null || !step.HasActivityController()) { return false; }
                    Entity mission = step.ActivityController().Value;
                    if (mission == null || !mission.IsAlive() || !mission.HasMission()) { return false; }
                    p.State = States.GroundMissionInfoAny;
                    // The window refuses the base class. What it would do at the start of the mission is the host's to do.
                    p.About = new global::Strategy.UI.Elements.GroundMissionInfoElement.Parameters(m.Interrupt, step, e => { });
                    break;
                case PopupKind.Intro:
                    p.State = States.StrategyIntro;
                    p.About = new Intro.Parameters();
                    break;
                case PopupKind.Picture:
                    IReference<Sprite> face = Portrait(m);
                    if (face == null) { goto default; }
                    p.State = States.Detailed;
                    p.About = new Picture(face, m.Title, m.Heading, m.SubHeading, m.Text, m.Interrupt);
                    break;
                default:
                    p.About = Words.Custom(m.Title, m.Heading.Length > 0 ? m.Heading + "\n\n" + m.Text : m.Text, m.Interrupt, OkButton(),
                        default(Artitas.Utils.Optional<Common.Commands.DialogTimeoutData>));
                    break;
            }
            Shown[m.Number] = p;
            if (IsOpen(world, p.State, p.About)) { Log.Info("popup: no=" + m.Number + " " + m.Kind + " is open already"); return true; }
            Showing = true;
            try
            {
                world.HandleTrigger(Triggers.ShowModal, (Common.UI.DataStructures.IUIParameters)p.About, p.State,
                    StrategyUISystem.ShowModalParameters.Default(m.Kind == PopupKind.Intro ? int.MaxValue : 0));
            }
            catch (Exception ex) { Log.Exception("popup show " + m.Kind, ex); }
            finally { Showing = false; }
            Log.Info("popup: shown no=" + m.Number + " " + m.Kind + " as " + p.State
                + " after " + (int)((Time.realtimeSinceStartup - q.Since) * 1000f) + "ms");
            return true;
        }

        // By reflection only because of its last argument, a TextMeshPro type this project does not reference.
        private static DialogBoxCallbacks OkButton()
        {
            var ok = new DialogBoxCallbacks();
            foreach (MethodInfo add in typeof(DialogBoxCallbacks).GetMethods())
            {
                ParameterInfo[] p = add.GetParameters();
                if (add.Name != "Add" || p.Length != 6 || p[3].ParameterType != typeof(bool)) { continue; }
                add.Invoke(ok, new object[] { Common.Systems.DialogSystem.ACCEPT, (string)Xenonauts.XenonautsTranslation.DIALOG_OK, null, false, null, Centered(p[5].ParameterType) });
                break;
            }
            return ok;
        }

        private static object Centered(Type alignment) { return Enum.Parse(alignment, "Center"); }

        private static Entity Find(World world, int hostId)
        {
            Replication.EntityIdMap map = Replication.StateApplier.Map;
            int id = map != null ? map.GuestIdLive(hostId) : -1;
            return id >= 0 && world.EntityManager.IsAlive(id) ? world.EntityManager.GetEntity(id) : null;
        }

        private static IReference<Sprite> Portrait(ShowPopupMsg m)
        {
            try
            {
                if (!ShowPopupMsg.SafePath(m.Portrait)) { return null; }
                Enum screen = m.Screen > 0 && Enum.IsDefined(typeof(Xenonauts.GameScreens), m.Screen - 1) ? (Xenonauts.GameScreens)(m.Screen - 1) : (Enum)null;
                AssetReference<Sprite> r = AssetReference.Asset<Sprite>(m.Portrait, screen, default(Common.Content.DataStructures.Source), null, Artitas.Utils.Optional.None);
                return r.Exists() ? r : null;
            }
            catch (Exception ex) { Log.Warn("popup: portrait not found: " + ex.Message); return null; }
        }

        /// <summary>Next in the intro opens the base placement, which is the host's. Here it only closes the intro.</summary>
        private static bool IntroNextPrefix()
        {
            if (MirrorState.Mode == MirrorMode.Off) { return true; }
            World world = SaveReceiver.MirrorWorld;
            if (world != null) { world.QueueTrigger(Triggers.Hide); }
            return false;
        }

        // ------------------------------------------------------------------ the end of the campaign

        private enum Stage : byte { Waiting = 0, Screens = 1, Box = 2 }
        private static CampaignEndMsg _over;
        private static int _overNumber;
        /// <summary>Guest: how the campaign ended, while it is still being told; else null.</summary>
        internal static string Ending { get { return _over == null ? null : _over.Won ? "The campaign is won." : "The campaign is lost."; } }
        private static Stage _stage;
        private static bool _starting, _started;
        private static GUIStyle _style;

        private static bool EndPrefix(GameOverSystem __instance, out bool __state)
        {
            __state = false;
            if (MirrorState.Mode != MirrorMode.Off && !_starting)
            {
                Log.Info("popup: the end of the campaign is the host's to call");
                return false;
            }
            __state = __instance.StateMachine.IsInState(GameOverUIState.Wait);
            return true;
        }

        // Runs also when another patch skipped the original, so look at what really happened.
        private static void EndPostfix(GameOverSystem __instance, StartGameOverCommand __0, bool __state)
        {
            try
            {
                if (!__state || __instance.StateMachine.IsInState(GameOverUIState.Wait)) { return; }
                if (_starting) { _started = true; return; }
                Entity g = __0.GameOver;
                if (g == null) { return; }
                _end = new CampaignEndMsg
                {
                    Number = ++_number,
                    Won = Victory(g),
                    Name = g.HasName() ? Title(g.Name().value) : string.Empty,
                    Outcome = g.HasGameOverType() ? Title(g.GameOverType().Localize()) : string.Empty,
                    Why = g.HasDescription() ? ShowPopupMsg.Cut(g.Description().ToString(), ShowPopupMsg.MaxTextBytes) : string.Empty,
                };
                _endWorld = g.World;
                Log.Info("popup: campaign over, won=" + _end.Won + " \"" + _end.Name + "\" told the guest=" + Send(_end));
            }
            catch (Exception ex) { Log.Exception("popup campaign end", ex); }
        }

        private static bool Victory(Entity gameOver) { return gameOver.HasGameOverType() && gameOver.GameOverType().Is(GameOverType.Victory()); }

        internal static void OnCampaignEnd(CampaignEndMsg m)
        {
            if (m.Number == _overNumber) { return; }
            _overNumber = m.Number;
            _over = m;
            _stage = Stage.Waiting;
            Queue.Clear();
            Log.Info("popup: the host's campaign is over, won=" + m.Won + " \"" + m.Name + "\"");
        }

        private static void EndTick()
        {
            MirrorMode mode = MirrorState.Mode;
            if (_stage == Stage.Waiting)
            {
                if (mode != MirrorMode.Active && mode != MirrorMode.Detached) { return; } // still loading
                World world = SaveReceiver.MirrorWorld;
                if (world != null && world.IsMutationDelayed()) { return; }
                bool screens = mode == MirrorMode.Active && world != null && !Battle.BattleMirror.Watching && StartScreens(world);
                _stage = screens ? Stage.Screens : Stage.Box;
                Log.Info("popup: campaign end shown as " + _stage);
            }
            else if (mode == MirrorMode.Receiving) { _over = null; _overNumber = 0; } // the host went on with another campaign, which may end too
            else if (_stage == Stage.Screens && mode == MirrorMode.Detached) { LeaveNow(); }
        }

        /// <summary>The game's own closing screens, for the same ending in the guest's copy of the campaign.</summary>
        private static bool StartScreens(World world)
        {
            _starting = true;
            _started = false;
            try
            {
                foreach (Entity g in world.FindAllEntitiesMatching(Xenonauts.XenonautsArchetypes.GameOver))
                {
                    if (!g.HasName() || Title(g.Name().value) != _over.Name || Victory(g) != _over.Won) { continue; }
                    world.HandleEvent(new StartGameOverCommand { GameOver = g, AutoSave = false });
                    break;
                }
            }
            catch (Exception ex) { Log.Exception("popup closing screens", ex); }
            finally { _starting = false; }
            return _started;
        }

        /// <summary>Done with the end of the campaign: out of the session and to the main menu.</summary>
        internal static void LeaveNow()
        {
            if (_over == null) { return; }
            bool won = _over.Won;
            _over = null;
            Log.Info("popup: leaving the finished campaign");
            UI.CoopPanel.NoteCampaignOver(won);
            SessionClient.LeaveFinishedCampaign();
        }

        /// <summary>Runner.OnGUI: the box, when the closing screens could not be shown.</summary>
        internal static void Draw()
        {
            if (_over == null || _stage != Stage.Box) { return; }
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            Matrix4x4 old = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f)) * old;
            try
            {
                if (_style == null)
                {
                    _style = new GUIStyle(GUI.skin.box)
                    {
                        fontSize = 18, wordWrap = true, richText = false, alignment = TextAnchor.MiddleCenter, padding = new RectOffset(24, 24, 20, 20),
                    };
                    _style.normal.textColor = Color.white;
                }
                string text = BoxText;
                const float w = 700f;
                float h = Mathf.Min(_style.CalcHeight(new GUIContent(text), w), 600f);
                float x = (Screen.width / scale - w) * 0.5f, y = (Screen.height / scale - h) * 0.4f;
                GUI.Box(new Rect(x, y, w, h), text, _style);
                if (GUI.Button(new Rect(x + (w - 200f) * 0.5f, y + h + 8f, 200f, 36f), "Main menu")) { LeaveNow(); }
            }
            finally { GUI.matrix = old; }
        }

        internal static string BoxText
        {
            get
            {
                return _over == null || _stage != Stage.Box ? null
                    : (_over.Won ? "The campaign is won." : "The campaign is lost.")
                        + (_over.Name.Length > 0 ? "\n\n" + _over.Name : "")
                        + (_over.Why.Length > 0 ? "\n\n" + _over.Why : "");
            }
        }
    }
}
