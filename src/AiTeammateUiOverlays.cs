using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;

namespace AiTeammate
{
	public sealed class FloatingEndTurnOverlay : Control
	{
		private static FloatingEndTurnOverlay _instance;

		private Button _button;

		private Label _hint;

		private bool _hintShown;

		private bool _lastCombatActive;

		private bool _shownLogged;

		public static void Initialize()
		{
			try
			{
				if (_instance == null)
				{
					SceneTree sceneTree = Engine.GetMainLoop() as SceneTree;
					if (sceneTree == null || sceneTree.Root == null)
					{
						return;
					}
					_instance = new FloatingEndTurnOverlay();
					_instance.Name = "AiTeammateFloatingEndTurn";
					_instance.Visible = false;
					_instance.MouseFilter = MouseFilterEnum.Ignore;
					_instance.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect, LayoutPresetMode.Minsize);
					sceneTree.Root.CallDeferred("add_child", _instance);
					_instance.ZIndex = 2000;
					_instance._button = new Button();
					_instance._button.Name = "FloatingEndTurnButton";
					_instance._button.Text = "结束回合";
					_instance._button.Size = new Vector2(220f, 62f);
					_instance._button.AddThemeFontSizeOverride("font_size", 22);
					_instance._button.TooltipText = "结束 P1 回合";
					_instance._button.MouseFilter = MouseFilterEnum.Stop;
					_instance._button.Visible = false;
					_instance._button.Pressed += _instance.OnPressed;
					_instance.AddChild(_instance._button, false, InternalMode.Disabled);
					_instance._hint = new Label();
					_instance._hint.Text = "结束回合失灵时，点击右下悬浮按钮";
					_instance._hint.AddThemeFontSizeOverride("font_size", 18);
					_instance._hint.Visible = false;
					_instance._hint.MouseFilter = MouseFilterEnum.Ignore;
					_instance.AddChild(_instance._hint, false, InternalMode.Disabled);
				}
				GD.Print("[AiTeammate][Coord] floating-endturn-ready");
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] floating-endturn initialize failed: " + ex);
			}
		}

		private void OnPressed()
		{
			if (EndTurnHandlerFallbackPatch.IsP1TurnActive())
			{
				GD.Print("[AiTeammate][Coord] floating-endturn-click");
				EndTurnHandlerFallbackPatch.Submit("floating-endturn-click");
			}
		}

		public override void _Process(double delta)
		{
			if (!FlowCoordinator.FloatingEndTurnEnabled)
			{
				if (base.Visible) base.Visible = false;
				return;
			}
			bool flag = EndTurnHandlerFallbackPatch.IsP1TurnActive() && EndTurnHandlerFallbackPatch.IsCombatUiPresent();
			if (!TurnCoordinator.IsInCombat())
			{
				_hintShown = false;
			}
			if (flag && !_lastCombatActive && !_hintShown)
			{
				_hintShown = true;
				if (_hint != null)
				{
					_hint.Visible = true;
					_hint.Position = new Vector2(24f, 24f);
				}
				GD.Print("[AiTeammate][Coord] user-hint-shown: 结束回合失灵时点右下悬浮按钮");
			}
			if (!flag)
			{
				_shownLogged = false;
			}
			_lastCombatActive = flag;
			base.Visible = flag;
			if (_button != null)
			{
				Vector2 size = AiTeammateUiToggleOverlay.SafeGetViewportSize(this);
				base.Position = new Vector2(Math.Max(0f, size.X - 240f), Math.Max(0f, size.Y - 160f));
				_button.Visible = flag;
				if (flag && !_shownLogged)
				{
					_shownLogged = true;
					GD.Print("[AiTeammate][Coord] floating-endturn-shown canvas-layer=2000 mouse-filter=Stop");
				}
			}
		}
	}

	public sealed class AiTeammateUiToggleOverlay : CanvasLayer
	{
		private const string HotkeySearchTreeAction = "aiteammate_toggle_search_tree_f6";

		private const string HotkeyHoldKillAction = "aiteammate_toggle_hold_kill_f9";

		private const string HotkeyCoopSyncAction = "aiteammate_toggle_coop_sync_f10";

		private const string HotkeyReleaseAiTurnAction = "aiteammate_release_ai_turn_f7";

		private const string HotkeyBugReportAction = "aiteammate_export_bug_report_f11";

		private static StringName _hotkeySearchTreeName;

		private static StringName _hotkeyHoldKillName;

		private static StringName _hotkeyCoopSyncName;

		private static StringName _hotkeyReleaseAiTurnName;

		private static StringName _hotkeyBugReportName;

		private static void EnsureHotkeyStringNames()
		{
			if (_hotkeySearchTreeName == null) _hotkeySearchTreeName = new StringName(HotkeySearchTreeAction);
			if (_hotkeyHoldKillName == null) _hotkeyHoldKillName = new StringName(HotkeyHoldKillAction);
			if (_hotkeyCoopSyncName == null) _hotkeyCoopSyncName = new StringName(HotkeyCoopSyncAction);
			if (_hotkeyReleaseAiTurnName == null) _hotkeyReleaseAiTurnName = new StringName(HotkeyReleaseAiTurnAction);
			if (_hotkeyBugReportName == null) _hotkeyBugReportName = new StringName(HotkeyBugReportAction);
		}

		public static bool ShouldPollKeyboardHotkeys(bool isMobilePlatform)
		{
			return !isMobilePlatform;
		}

		private bool _hasAnchorLayoutCache = false;
		private Vector2 _lastAnchorViewportSize = Vector2.Zero;
		private float _lastAnchorSafeL = 0f;
		private float _lastAnchorSafeT = 0f;
		private float _lastAnchorSafeR = 0f;
		private float _lastAnchorSafeB = 0f;
		private float _lastAnchorPanelW = 0f;
		private float _lastAnchorPanelH = 0f;
		private bool _lastAnchorIsMobile = false;

		public static bool ShouldRecomputeAnchoredLayout(
			bool hasCache,
			float vpW, float vpH, float lastVpW, float lastVpH,
			float safeL, float safeT, float safeR, float safeB,
			float lastSafeL, float lastSafeT, float lastSafeR, float lastSafeB,
			float panelW, float panelH, float lastPanelW, float lastPanelH,
			bool isMobile, bool lastIsMobile)
		{
			if (!hasCache) return true;
			if (isMobile != lastIsMobile) return true;
			if (Math.Abs(vpW - lastVpW) > 0.5f || Math.Abs(vpH - lastVpH) > 0.5f) return true;
			if (Math.Abs(safeL - lastSafeL) > 0.5f || Math.Abs(safeT - lastSafeT) > 0.5f
				|| Math.Abs(safeR - lastSafeR) > 0.5f || Math.Abs(safeB - lastSafeB) > 0.5f) return true;
			if (Math.Abs(panelW - lastPanelW) > 0.5f || Math.Abs(panelH - lastPanelH) > 0.5f) return true;
			return false;
		}

		private static AiTeammateUiToggleOverlay _instance;

		private Control _root;

		private PanelContainer _panel;

		private VBoxContainer _vbox;

		private HBoxContainer _header;

		private Label _titleLabel;

		private Button _btnFold;

		private Button _btnSearchTree;

		private Button _btnReviewPause;

		private Button _btnHoldKill;

		private Button _btnPerfMode;

		private Button _btnCoopSyncMode;

		private Button _btnDeferTreasureRelicToHumans;

		private Button _btnReleaseAiTurn;

		private Button _btnManualPotion;

		private PanelContainer _manualPotionPanel;

		private Button _btnBotNames;

		private PanelContainer _botNamesPanel;

		private VBoxContainer _botNamesVBox;

		private bool _botNamesPanelOpen = false;

		private bool _lastBotNamesVisibleUi = false;

		private readonly List<int> _botNameEditSlots = new List<int>();

		private readonly List<LineEdit> _botNameEdits = new List<LineEdit>();

		private VBoxContainer _manualPotionOuterVBox;

		private Label _manualPotionStatusLabel;

		private ScrollContainer _manualPotionScroll;

		private VBoxContainer _manualPotionListVBox;

		private bool _lastManualPotionVisibleUi = false;

		private bool _lastManualPotionPendingUi = false;

		private string _manualPotionToastText = "";

		private double _manualPotionToastUntilSec = 0.0;

		private bool _manualPotionMenuOpen = false;

		private int _manualPotionLevel = 0;

		private ulong _manualPotionSelectedBotNetId = 0UL;

		private int _manualPotionSelectedSlotIndex = -1;

		private int _manualPotionOpenCombatGen = -1;

		private bool _manualPotionOpenInCombat = false;

		private int _manualPotionOpenRound = -1;

		private object _manualPotionOpenRoomRef = null;

		private Button _btnLocalRoomRestart;

		private Label _modCompatHintLabel;

		private bool _lastWaitingForP1Ui = false;

		private string _lastModCompatNoticeUi = "";

		private LocalSlState _lastLocalSlStateUi = LocalSlState.Idle;

		private bool _lastLocalSlVisibleUi = false;

		private Button _btnForceTreasurePick;

		private bool _lastTreasureRescueVisibleUi = false;

		private Button _btnExportBugReport;

		private double _bugReportToastRemainingSec = 0.0;

		private StyleBoxFlat _panelStyle;

		private PanelContainer _treePanel;

		private VBoxContainer _treeVBox;

		private Label _treeHeaderLabel;

		private Button _treeSwitchActorBtn;

		private Button _treeApproveBtn;

		private Button _treeApproveAllBtn;

		private Button _treeRecomputeBtn;

		private Button _treeFoldBtn;

		private ScrollContainer _treeScroll;

		private Label _treeBodyLabel;

		private bool _treeCollapsed = false;

		private bool _treeDragging = false;

		private Vector2 _treeDragOffset = Vector2.Zero;

		private string _treeSelectedActor = "DUO";

		private double _treeRefreshAccum = 0.0;

		public static volatile bool _treeUiDirty = false;

		private static long _lastRenderedSnapshotVersion = -1L;

		private string _lastRenderedBodyText = "";

		private string _lastRenderedHeaderText = "";

		private bool _lastApproveVisible = false;

		private string _lastApproveText = "";

		private bool _lastApproveAllVisible = false;

		private static string _lastTreePhaseStatus = "";

		private bool _isCollapsed = true;

		public static readonly string[] SupportedToggleButtons = new string[3] { "禁杀模式: 开/关 [F9]", "算力: 高性能/流畅", "顺序出牌: 开/关 [F10]" };

		private static double _lastEnsureInitAttemptSec = -10.0;

		public static void GetManualPotionMenuMetrics(
			bool isMobile,
			out float btnWidth,
			out float btnHeight,
			out int fontSize,
			out int separation)
		{
			if (isMobile)
			{
				btnWidth = 240f;
				btnHeight = 46f;
				fontSize = 15;
				separation = 8;
			}
			else
			{
				btnWidth = 200f;
				btnHeight = 30f;
				fontSize = 13;
				separation = 4;
			}
		}

		public static float ComputeManualPotionScrollHeight(
			float safeViewportHeight,
			int itemCount,
			float itemHeight,
			float separation)
		{
			float vh = (safeViewportHeight > 120f) ? safeViewportHeight : 720f;
			float maxH = Math.Max(90f, vh * 0.44f);
			int cnt = Math.Max(1, itemCount);
			float contentH = (float)cnt * itemHeight + (float)Math.Max(0, cnt - 1) * separation + 8f;
			return Math.Min(maxH, contentH);
		}

		public static void GetControlMetrics(
			bool isMobile,
			out float foldWidth,
			out float foldHeight,
			out float btnWidth,
			out float btnHeight,
			out int titleFontSize,
			out int foldFontSize,
			out int btnFontSize)
		{
			if (isMobile)
			{
				foldWidth = 48f;
				foldHeight = 36f;
				btnWidth = 220f;
				btnHeight = 40f;
				titleFontSize = 16;
				foldFontSize = 15;
				btnFontSize = 15;
			}
			else
			{
				foldWidth = 26f;
				foldHeight = 22f;
				btnWidth = 185f;
				btnHeight = 28f;
				titleFontSize = 12;
				foldFontSize = 11;
				btnFontSize = 13;
			}
		}

		public static void ComputeAnchoredPanelPosition(
			float viewportWidth,
			float viewportHeight,
			float panelWidth,
			float panelHeight,
			bool isMobile,
			float safeLeft,
			float safeTop,
			float safeRight,
			float safeBottom,
			out float posX,
			out float posY)
		{
			float vw = (viewportWidth > 1f) ? viewportWidth : 1280f;
			float vh = (viewportHeight > 1f) ? viewportHeight : 720f;
			float pw = Math.Max(40f, panelWidth);
			float ph = Math.Max(28f, panelHeight);
			float effLeft = (safeLeft > 0f && safeLeft < vw * 0.45f) ? safeLeft : 0f;
			float effTop = (safeTop > 0f && safeTop < vh * 0.45f) ? safeTop : 0f;
			float effRight = (safeRight > effLeft + pw && safeRight <= vw) ? safeRight : vw;
			float effBottom = (safeBottom > effTop + ph && safeBottom <= vh) ? safeBottom : vh;
			float marginRight = isMobile ? 32f : 20f;
			float topOffset = isMobile ? Math.Max(effTop + 88f, 96f) : Math.Max(effTop + 60f, 60f);
			float minX = effLeft + 8f;
			float maxX = Math.Max(minX, effRight - pw - 8f);
			float minY = effTop + 8f;
			float maxY = Math.Max(minY, effBottom - ph - 8f);
			float targetX = effRight - pw - marginRight;
			float targetY = topOffset;
			posX = Math.Max(minX, Math.Min(targetX, maxX));
			posY = Math.Max(minY, Math.Min(targetY, maxY));
		}

		private static void TryGetViewportSafeRect(Vector2 viewportSize, out float safeLeft, out float safeTop, out float safeRight, out float safeBottom)
		{
			safeLeft = 0f;
			safeTop = 0f;
			safeRight = viewportSize.X;
			safeBottom = viewportSize.Y;
			try
			{
				Rect2I safeArea = DisplayServer.GetDisplaySafeArea();
				Vector2I winSize = DisplayServer.WindowGetSize();
				if (safeArea.Size.X > 0 && safeArea.Size.Y > 0 && winSize.X > 0 && winSize.Y > 0 && viewportSize.X > 0f && viewportSize.Y > 0f)
				{
					float scaleX = viewportSize.X / (float)winSize.X;
					float scaleY = viewportSize.Y / (float)winSize.Y;
					safeLeft = Math.Max(0f, (float)safeArea.Position.X * scaleX);
					safeTop = Math.Max(0f, (float)safeArea.Position.Y * scaleY);
					safeRight = Math.Min(viewportSize.X, (float)(safeArea.Position.X + safeArea.Size.X) * scaleX);
					safeBottom = Math.Min(viewportSize.Y, (float)(safeArea.Position.Y + safeArea.Size.Y) * scaleY);
				}
			}
			catch
			{
			}
		}

		public static bool EnsureInitialized()
		{
			try
			{
				if (HeadlessClimbRuntime.IsHeadlessActive)
				{
					return false;
				}
				if (_instance != null && GodotObject.IsInstanceValid(_instance))
				{
					if (!_instance.IsInsideTree())
					{
						SceneTree st = Engine.GetMainLoop() as SceneTree;
						if (st != null && st.Root != null && _instance.GetParent() == null)
						{
							st.Root.CallDeferred("add_child", _instance);
							BattleTraceRecorder.SafePrint("[AiTeammate][UI] toggle-overlay re-attached to SceneTree.Root");
						}
					}
					return true;
				}
				Initialize();
				return _instance != null && GodotObject.IsInstanceValid(_instance);
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][UI] EnsureInitialized error: " + ex.Message);
				return false;
			}
		}

		public static bool IsReviewUiDebugEnabled()
		{
			try
			{
				string env = System.Environment.GetEnvironmentVariable("AITEAMMATE_DEBUG_REVIEW_UI");
				return !string.IsNullOrEmpty(env) && env.Trim() == "1";
			}
			catch
			{
				return false;
			}
		}

		public static bool IsSearchTreeDebugEnabled()
		{
			try
			{
				string env = System.Environment.GetEnvironmentVariable("AITEAMMATE_DEBUG_SEARCH_TREE");
				return !string.IsNullOrEmpty(env) && env.Trim() == "1";
			}
			catch
			{
				return false;
			}
		}

		private bool _isDragging = false;

		private bool _hasUserDragged = false;

		private Vector2 _dragOffset = Vector2.Zero;

		private Vector2 _touchDragStartPanelPos = Vector2.Zero;

		private const float TouchDragThresholdPx = 6f;

		public static void ComputeTouchDragUpdate(
			Vector2 currentPanelPos,
			Vector2 dragAnchorLocal,
			Vector2 currentTouchLocal,
			Vector2 touchStartPanelPos,
			float thresholdPx,
			out Vector2 nextPanelPos,
			out bool crossedThreshold)
		{
			Vector2 delta = currentTouchLocal - dragAnchorLocal;
			nextPanelPos = currentPanelPos + delta;
			Vector2 totalMove = nextPanelPos - touchStartPanelPos;
			crossedThreshold = (totalMove.X * totalMove.X + totalMove.Y * totalMove.Y) >= (thresholdPx * thresholdPx);
		}

		private static bool _hotkeysRegistered = false;

		private static CombatState _lastObservedTreeCombatRef;

		public static bool DefaultCollapsed
		{
			get
			{
				return true;
			}
		}

		public static bool IsCollapsedForTesting
		{
			get
			{
				return _instance == null || _instance._isCollapsed;
			}
		}

		public static void MarkSearchTreeDirty()
		{
			if (!HeadlessClimbRuntime.IsHeadlessActive)
			{
				_treeUiDirty = true;
			}
		}

		public static void Initialize()
		{
			try
			{
				if (_instance == null || !GodotObject.IsInstanceValid(_instance))
				{
					SceneTree sceneTree = Engine.GetMainLoop() as SceneTree;
					if (sceneTree == null || sceneTree.Root == null)
					{
						BattleTraceRecorder.SafePrint("[AiTeammate][UI] toggle-overlay deferred: SceneTree.Root not ready yet");
						return;
					}
					if (sceneTree != null && sceneTree.Root != null)
					{
						bool isMobile = FlowCoordinator.IsMobilePlatform();
						float foldW, foldH, btnW, btnH;
						int titleFont, foldFont, btnFont;
						GetControlMetrics(isMobile, out foldW, out foldH, out btnW, out btnH, out titleFont, out foldFont, out btnFont);
						_instance = new AiTeammateUiToggleOverlay();
						_instance.Name = "AiTeammateUiToggleOverlay";
						_instance.Layer = 128;
						_instance.FollowViewportEnabled = false;
						_instance.Visible = true;
						_instance._root = new Control();
						_instance._root.Name = "RootControl";
						_instance._root.MouseFilter = Control.MouseFilterEnum.Ignore;
						_instance._root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect, Control.LayoutPresetMode.Minsize);
						_instance.AddChild(_instance._root, false, InternalMode.Disabled);
						_instance._panel = new PanelContainer();
						_instance._panel.Name = "TogglePanel";
						_instance._panel.MouseFilter = Control.MouseFilterEnum.Stop;
						StyleBoxFlat styleBoxFlat = new StyleBoxFlat();
						styleBoxFlat.BgColor = new Color(0.08f, 0.1f, 0.16f, isMobile ? 0.82f : 0.65f);
						styleBoxFlat.BorderColor = new Color(0.35f, 0.45f, 0.65f, 0.9f);
						styleBoxFlat.SetBorderWidthAll(isMobile ? 2 : 1);
						styleBoxFlat.SetCornerRadiusAll(8);
						styleBoxFlat.ContentMarginLeft = isMobile ? 10f : 8f;
						styleBoxFlat.ContentMarginRight = isMobile ? 10f : 8f;
						styleBoxFlat.ContentMarginTop = isMobile ? 8f : 6f;
						styleBoxFlat.ContentMarginBottom = isMobile ? 8f : 6f;
						_instance._panelStyle = styleBoxFlat;
						_instance._panel.AddThemeStyleboxOverride("panel", styleBoxFlat);
						_instance._vbox = new VBoxContainer();
						_instance._vbox.AddThemeConstantOverride("separation", isMobile ? 8 : 4);
						_instance._vbox.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._panel.AddChild(_instance._vbox, false, InternalMode.Disabled);
						_instance._header = new HBoxContainer();
						_instance._header.AddThemeConstantOverride("separation", isMobile ? 8 : 6);
						_instance._header.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._titleLabel = new Label();
						_instance._titleLabel.Text = "AI";
						_instance._titleLabel.AddThemeFontSizeOverride("font_size", titleFont);
						_instance._titleLabel.AddThemeColorOverride("font_color", new Color(0.85f, 0.9f, 1f, 0.95f));
						_instance._titleLabel.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._titleLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
						_instance._header.AddChild(_instance._titleLabel, false, InternalMode.Disabled);
						_instance._btnFold = new Button();
						_instance._btnFold.Text = "[+]";
						_instance._btnFold.CustomMinimumSize = new Vector2(foldW, foldH);
						_instance._btnFold.AddThemeFontSizeOverride("font_size", foldFont);
						_instance._btnFold.FocusMode = Control.FocusModeEnum.None;
						_instance._btnFold.Pressed += _instance.OnFoldPressed;
						_instance._header.AddChild(_instance._btnFold, false, InternalMode.Disabled);
						_instance._vbox.AddChild(_instance._header, false, InternalMode.Disabled);
						bool debugSearchTree = IsSearchTreeDebugEnabled();
						if (debugSearchTree)
						{
							_instance._btnSearchTree = new Button();
							_instance._btnSearchTree.CustomMinimumSize = new Vector2(btnW, btnH);
							_instance._btnSearchTree.AddThemeFontSizeOverride("font_size", btnFont);
							_instance._btnSearchTree.FocusMode = Control.FocusModeEnum.None;
							_instance._btnSearchTree.TooltipText = "切换 AiTeammate 搜索树透视面板 (F6)";
							_instance._btnSearchTree.Pressed += OnSearchTreePressed;
							_instance._vbox.AddChild(_instance._btnSearchTree, false, InternalMode.Disabled);
						}
						if (IsReviewUiDebugEnabled())
						{
							_instance._btnReviewPause = new Button();
							_instance._btnReviewPause.CustomMinimumSize = new Vector2(btnW, btnH);
							_instance._btnReviewPause.AddThemeFontSizeOverride("font_size", btnFont);
							_instance._btnReviewPause.FocusMode = Control.FocusModeEnum.None;
							_instance._btnReviewPause.TooltipText = "测试审阅三档开关：关(默认) / 首回合 / 每回合逐轮暂停审阅";
							_instance._btnReviewPause.Pressed += OnReviewPausePressed;
							_instance._vbox.AddChild(_instance._btnReviewPause, false, InternalMode.Disabled);
						}
						else
						{
							FlowCoordinator.CurrentReviewMode = FlowCoordinator.CombatReviewMode.Off;
						}
						_instance._btnHoldKill = new Button();
						_instance._btnHoldKill.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnHoldKill.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnHoldKill.FocusMode = Control.FocusModeEnum.None;
						_instance._btnHoldKill.TooltipText = "当前战斗禁杀开关：开启后 AI 不抢人头，战斗结束自动复位 (F9)";
						_instance._btnHoldKill.Pressed += OnHoldKillPressed;
						_instance._vbox.AddChild(_instance._btnHoldKill, false, InternalMode.Disabled);
						_instance._btnPerfMode = new Button();
						_instance._btnPerfMode.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnPerfMode.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnPerfMode.FocusMode = Control.FocusModeEnum.None;
						_instance._btnPerfMode.TooltipText = "战斗算力模式：高性能(CrossAttn精排) / 流畅(低配省电，跳过精排；移动端限制 240节点/6宽、12ms预算、0.25s冷却)";
						_instance._btnPerfMode.Pressed += OnPerfModePressed;
						_instance._vbox.AddChild(_instance._btnPerfMode, false, InternalMode.Disabled);
						_instance._btnCoopSyncMode = new Button();
						_instance._btnCoopSyncMode.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnCoopSyncMode.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnCoopSyncMode.FocusMode = Control.FocusModeEnum.None;
						_instance._btnCoopSyncMode.TooltipText = "顺序出牌模式：开启后等真人玩家点击结束回合再由 AI 顺序出牌，零抢帧不卡顿 (F10)";
						_instance._btnCoopSyncMode.Pressed += OnCoopSyncModePressed;
						_instance._vbox.AddChild(_instance._btnCoopSyncMode, false, InternalMode.Disabled);
						_instance._btnDeferTreasureRelicToHumans = new Button();
						_instance._btnDeferTreasureRelicToHumans.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnDeferTreasureRelicToHumans.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnDeferTreasureRelicToHumans.FocusMode = Control.FocusModeEnum.None;
						_instance._btnDeferTreasureRelicToHumans.TooltipText = "宝箱房先等真人玩家选完遗物，再由 AI 从剩余遗物中挑选（联机房默认等待；无头模式自动跳过）";
						_instance._btnDeferTreasureRelicToHumans.Pressed += OnDeferTreasureRelicToHumansPressed;
						_instance._vbox.AddChild(_instance._btnDeferTreasureRelicToHumans, false, InternalMode.Disabled);
						_instance._btnReleaseAiTurn = new Button();
						_instance._btnReleaseAiTurn.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnReleaseAiTurn.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnReleaseAiTurn.FocusMode = Control.FocusModeEnum.None;
						_instance._btnReleaseAiTurn.Text = isMobile ? "放行 AI 行动" : "放行 AI 行动 [F7]";
						_instance._btnReleaseAiTurn.TooltipText = "在『顺序出牌』模式下立即放行全体 AI 队友执行本回合操作 (F7)";
						_instance._btnReleaseAiTurn.Visible = false;
						_instance._btnReleaseAiTurn.Pressed += OnReleaseAiTurnPressed;
						_instance._vbox.AddChild(_instance._btnReleaseAiTurn, false, InternalMode.Disabled);
						_instance._btnManualPotion = new Button();
						_instance._btnManualPotion.Name = "ManualBotPotionButton";
						_instance._btnManualPotion.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnManualPotion.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnManualPotion.FocusMode = Control.FocusModeEnum.None;
						_instance._btnManualPotion.MouseFilter = Control.MouseFilterEnum.Stop;
						_instance._btnManualPotion.Text = "扔药水 ▸";
						_instance._btnManualPotion.TooltipText = "手动指挥托管的 AI 队友使用/投掷药水（三级折叠菜单）";
						_instance._btnManualPotion.AddThemeColorOverride("font_color", new Color(0.65f, 0.92f, 1f, 0.98f));
						_instance._btnManualPotion.Visible = false;
						_instance._btnManualPotion.Pressed += _instance.OnManualPotionRootPressed;
						_instance._vbox.AddChild(_instance._btnManualPotion, false, InternalMode.Disabled);
						_instance._manualPotionPanel = new PanelContainer();
						_instance._manualPotionPanel.Name = "ManualBotPotionPanel";
						_instance._manualPotionPanel.MouseFilter = Control.MouseFilterEnum.Stop;
						_instance._manualPotionPanel.Visible = false;
						StyleBoxFlat mpPanelStyle = new StyleBoxFlat();
						mpPanelStyle.BgColor = new Color(0.05f, 0.07f, 0.12f, 0.94f);
						mpPanelStyle.BorderColor = new Color(0.32f, 0.52f, 0.75f, 0.85f);
						mpPanelStyle.SetBorderWidthAll(1);
						mpPanelStyle.SetCornerRadiusAll(6);
						mpPanelStyle.SetContentMarginAll(isMobile ? 6f : 4f);
						_instance._manualPotionPanel.AddThemeStyleboxOverride("panel", mpPanelStyle);
						_instance._manualPotionOuterVBox = new VBoxContainer();
						_instance._manualPotionOuterVBox.AddThemeConstantOverride("separation", isMobile ? 6 : 4);
						_instance._manualPotionOuterVBox.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._manualPotionPanel.AddChild(_instance._manualPotionOuterVBox, false, InternalMode.Disabled);
						_instance._manualPotionStatusLabel = new Label();
						_instance._manualPotionStatusLabel.AddThemeFontSizeOverride("font_size", isMobile ? 13 : 11);
						_instance._manualPotionStatusLabel.AddThemeColorOverride("font_color", new Color(1f, 0.65f, 0.35f, 0.98f));
						_instance._manualPotionStatusLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
						_instance._manualPotionStatusLabel.MouseFilter = Control.MouseFilterEnum.Ignore;
						_instance._manualPotionStatusLabel.Visible = false;
						_instance._manualPotionOuterVBox.AddChild(_instance._manualPotionStatusLabel, false, InternalMode.Disabled);
						_instance._manualPotionScroll = new ScrollContainer();
						_instance._manualPotionScroll.Name = "ManualBotPotionScroll";
						_instance._manualPotionScroll.HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled;
						_instance._manualPotionScroll.VerticalScrollMode = ScrollContainer.ScrollMode.Auto;
						_instance._manualPotionScroll.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._manualPotionListVBox = new VBoxContainer();
						float mpBtnW, mpBtnH;
						int mpFont, mpSep;
						GetManualPotionMenuMetrics(isMobile, out mpBtnW, out mpBtnH, out mpFont, out mpSep);
						_instance._manualPotionListVBox.AddThemeConstantOverride("separation", mpSep);
						_instance._manualPotionListVBox.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
						_instance._manualPotionListVBox.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._manualPotionScroll.AddChild(_instance._manualPotionListVBox, false, InternalMode.Disabled);
						_instance._manualPotionOuterVBox.AddChild(_instance._manualPotionScroll, false, InternalMode.Disabled);
						_instance._vbox.AddChild(_instance._manualPotionPanel, false, InternalMode.Disabled);
						_instance._btnBotNames = new Button();
						_instance._btnBotNames.Name = "BotCustomNamesButton";
						_instance._btnBotNames.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnBotNames.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnBotNames.FocusMode = Control.FocusModeEnum.None;
						_instance._btnBotNames.MouseFilter = Control.MouseFilterEnum.Stop;
						_instance._btnBotNames.Text = "AI 改名 ▸";
						_instance._btnBotNames.TooltipText = "自定义当前局内 AI 队友显示名称（自动保存并实时刷新名牌）";
						_instance._btnBotNames.Visible = false;
						_instance._btnBotNames.Pressed += _instance.OnBotNamesTogglePressed;
						_instance._vbox.AddChild(_instance._btnBotNames, false, InternalMode.Disabled);
						_instance._botNamesPanel = new PanelContainer();
						_instance._botNamesPanel.Name = "BotCustomNamesPanel";
						_instance._botNamesPanel.MouseFilter = Control.MouseFilterEnum.Stop;
						_instance._botNamesPanel.Visible = false;
						StyleBoxFlat bnPanelStyle = new StyleBoxFlat();
						bnPanelStyle.BgColor = new Color(0.05f, 0.07f, 0.12f, 0.94f);
						bnPanelStyle.BorderColor = new Color(0.32f, 0.52f, 0.75f, 0.85f);
						bnPanelStyle.SetBorderWidthAll(1);
						bnPanelStyle.SetCornerRadiusAll(6);
						bnPanelStyle.SetContentMarginAll(isMobile ? 6f : 4f);
						_instance._botNamesPanel.AddThemeStyleboxOverride("panel", bnPanelStyle);
						_instance._botNamesVBox = new VBoxContainer();
						_instance._botNamesVBox.AddThemeConstantOverride("separation", isMobile ? 6 : 4);
						_instance._botNamesVBox.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._botNamesPanel.AddChild(_instance._botNamesVBox, false, InternalMode.Disabled);
						_instance._vbox.AddChild(_instance._botNamesPanel, false, InternalMode.Disabled);
						_instance._btnLocalRoomRestart = new Button();
						_instance._btnLocalRoomRestart.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnLocalRoomRestart.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnLocalRoomRestart.FocusMode = Control.FocusModeEnum.None;
						_instance._btnLocalRoomRestart.Text = LocalRoomRestartSlController.LabelIdle;
						_instance._btnLocalRoomRestart.TooltipText = "重载本房间入口存档并自动重连本地 AI 队友（需 2.5 秒内二次点击确认；仅本地 AI 联机生效）";
						_instance._btnLocalRoomRestart.Visible = false;
						_instance._btnLocalRoomRestart.Pressed += OnLocalRoomRestartPressed;
						_instance._vbox.AddChild(_instance._btnLocalRoomRestart, false, InternalMode.Disabled);
						_instance._btnForceTreasurePick = new Button();
						_instance._btnForceTreasurePick.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnForceTreasurePick.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnForceTreasurePick.FocusMode = Control.FocusModeEnum.None;
						_instance._btnForceTreasurePick.Text = "强制AI选遗物";
						_instance._btnForceTreasurePick.TooltipText = "检测到宝箱房 AI 超过 3 秒未完成选遗物：点击立即强制所有未投票 AI 选定遗物并推进";
						_instance._btnForceTreasurePick.AddThemeColorOverride("font_color", new Color(1f, 0.78f, 0.28f));
						_instance._btnForceTreasurePick.Visible = false;
						_instance._btnForceTreasurePick.Pressed += OnForceTreasurePickPressed;
						_instance._vbox.AddChild(_instance._btnForceTreasurePick, false, InternalMode.Disabled);
						_instance._btnExportBugReport = new Button();
						_instance._btnExportBugReport.CustomMinimumSize = new Vector2(btnW, btnH);
						_instance._btnExportBugReport.AddThemeFontSizeOverride("font_size", btnFont);
						_instance._btnExportBugReport.FocusMode = Control.FocusModeEnum.None;
						_instance._btnExportBugReport.Text = isMobile ? "打包排障日志" : "打包排障日志 [F11]";
						_instance._btnExportBugReport.TooltipText = "一键将当前 godot.log + 房间/Mod/权重快照打包到桌面（黑屏时直接按 F11 同样生效）";
						_instance._btnExportBugReport.Visible = false;
						_instance._btnExportBugReport.Pressed += OnExportBugReportPressed;
						_instance._vbox.AddChild(_instance._btnExportBugReport, false, InternalMode.Disabled);
						_instance._modCompatHintLabel = new Label();
						_instance._modCompatHintLabel.AddThemeFontSizeOverride("font_size", 11);
						_instance._modCompatHintLabel.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.35f, 0.98f));
						_instance._modCompatHintLabel.MouseFilter = Control.MouseFilterEnum.Ignore;
						_instance._modCompatHintLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
						_instance._modCompatHintLabel.CustomMinimumSize = new Vector2(185f, 0f);
						_instance._modCompatHintLabel.Visible = false;
						_instance._vbox.AddChild(_instance._modCompatHintLabel, false, InternalMode.Disabled);
						_instance.ApplyCollapsedState();
						if (debugSearchTree)
						{
						_instance._treePanel = new PanelContainer();
						_instance._treePanel.Name = "SearchTreeInspectorPanel";
						_instance._treePanel.MouseFilter = Control.MouseFilterEnum.Pass;
						StyleBoxFlat styleBoxFlat2 = new StyleBoxFlat();
						styleBoxFlat2.BgColor = new Color(0.06f, 0.08f, 0.14f, 0.88f);
						styleBoxFlat2.BorderColor = new Color(0.3f, 0.55f, 0.78f, 0.9f);
						styleBoxFlat2.SetBorderWidthAll(1);
						styleBoxFlat2.SetCornerRadiusAll(6);
						styleBoxFlat2.ContentMarginLeft = 12f;
						styleBoxFlat2.ContentMarginRight = 12f;
						styleBoxFlat2.ContentMarginTop = 9f;
						styleBoxFlat2.ContentMarginBottom = 9f;
						_instance._treePanel.AddThemeStyleboxOverride("panel", styleBoxFlat2);
						_instance._treePanel.CustomMinimumSize = new Vector2(650f, 80f);
						_instance._treeVBox = new VBoxContainer();
						_instance._treeVBox.AddThemeConstantOverride("separation", 6);
						_instance._treeVBox.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._treePanel.AddChild(_instance._treeVBox, false, InternalMode.Disabled);
						HBoxContainer hBoxContainer = new HBoxContainer();
						hBoxContainer.AddThemeConstantOverride("separation", 6);
						hBoxContainer.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._treeHeaderLabel = new Label();
						_instance._treeHeaderLabel.Text = "搜索树透视 [F6]";
						_instance._treeHeaderLabel.AddThemeFontSizeOverride("font_size", 16);
						_instance._treeHeaderLabel.AddThemeColorOverride("font_color", new Color(0.75f, 0.92f, 1f, 0.98f));
						_instance._treeHeaderLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
						_instance._treeHeaderLabel.MouseFilter = Control.MouseFilterEnum.Pass;
						hBoxContainer.AddChild(_instance._treeHeaderLabel, false, InternalMode.Disabled);
						_instance._treeSwitchActorBtn = new Button();
						_instance._treeSwitchActorBtn.Text = "DUO";
						_instance._treeSwitchActorBtn.CustomMinimumSize = new Vector2(54f, 28f);
						_instance._treeSwitchActorBtn.AddThemeFontSizeOverride("font_size", 13);
						_instance._treeSwitchActorBtn.FocusMode = Control.FocusModeEnum.None;
						_instance._treeSwitchActorBtn.Pressed += _instance.OnTreeSwitchActorPressed;
						hBoxContainer.AddChild(_instance._treeSwitchActorBtn, false, InternalMode.Disabled);
						_instance._treeApproveBtn = new Button();
						_instance._treeApproveBtn.Text = "放行本场(F8)";
						_instance._treeApproveBtn.CustomMinimumSize = new Vector2(112f, 28f);
						_instance._treeApproveBtn.AddThemeFontSizeOverride("font_size", 13);
						_instance._treeApproveBtn.FocusMode = Control.FocusModeEnum.None;
						_instance._treeApproveBtn.Visible = false;
						_instance._treeApproveBtn.Pressed += _instance.OnTreeApprovePressed;
						hBoxContainer.AddChild(_instance._treeApproveBtn, false, InternalMode.Disabled);
						_instance._treeApproveAllBtn = new Button();
						_instance._treeApproveAllBtn.Text = "直接打完本场";
						_instance._treeApproveAllBtn.CustomMinimumSize = new Vector2(108f, 28f);
						_instance._treeApproveAllBtn.AddThemeFontSizeOverride("font_size", 13);
						_instance._treeApproveAllBtn.FocusMode = Control.FocusModeEnum.None;
						_instance._treeApproveAllBtn.Visible = false;
						_instance._treeApproveAllBtn.Pressed += _instance.OnTreeApproveAllPressed;
						hBoxContainer.AddChild(_instance._treeApproveAllBtn, false, InternalMode.Disabled);
						_instance._treeRecomputeBtn = new Button();
						_instance._treeRecomputeBtn.Text = "重算";
						_instance._treeRecomputeBtn.CustomMinimumSize = new Vector2(52f, 28f);
						_instance._treeRecomputeBtn.AddThemeFontSizeOverride("font_size", 13);
						_instance._treeRecomputeBtn.FocusMode = Control.FocusModeEnum.None;
						_instance._treeRecomputeBtn.Pressed += _instance.OnTreeRecomputePressed;
						hBoxContainer.AddChild(_instance._treeRecomputeBtn, false, InternalMode.Disabled);
						_instance._treeFoldBtn = new Button();
						_instance._treeFoldBtn.Text = "[-]";
						_instance._treeFoldBtn.CustomMinimumSize = new Vector2(32f, 28f);
						_instance._treeFoldBtn.AddThemeFontSizeOverride("font_size", 13);
						_instance._treeFoldBtn.FocusMode = Control.FocusModeEnum.None;
						_instance._treeFoldBtn.Pressed += _instance.OnTreeFoldPressed;
						hBoxContainer.AddChild(_instance._treeFoldBtn, false, InternalMode.Disabled);
						_instance._treeVBox.AddChild(hBoxContainer, false, InternalMode.Disabled);
						_instance._treeScroll = new ScrollContainer();
						_instance._treeScroll.Name = "SearchTreeScroll";
						_instance._treeScroll.HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled;
						_instance._treeScroll.VerticalScrollMode = ScrollContainer.ScrollMode.Auto;
						_instance._treeScroll.CustomMinimumSize = new Vector2(630f, 140f);
						_instance._treeScroll.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
						_instance._treeScroll.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._treeBodyLabel = new Label();
						_instance._treeBodyLabel.Text = "等待战斗搜索树快照...";
						_instance._treeBodyLabel.AddThemeFontSizeOverride("font_size", 15);
						_instance._treeBodyLabel.AddThemeConstantOverride("line_spacing", 4);
						_instance._treeBodyLabel.AddThemeColorOverride("font_color", new Color(0.92f, 0.95f, 0.99f, 0.98f));
						_instance._treeBodyLabel.MouseFilter = Control.MouseFilterEnum.Pass;
						_instance._treeBodyLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
						_instance._treeBodyLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
						_instance._treeBodyLabel.CustomMinimumSize = new Vector2(616f, 0f);
						_instance._treeScroll.AddChild(_instance._treeBodyLabel, false, InternalMode.Disabled);
						_instance._treeVBox.AddChild(_instance._treeScroll, false, InternalMode.Disabled);
						_instance._treePanel.GuiInput += _instance.OnTreePanelGuiInput;
						_instance._treePanel.Position = new Vector2(20f, 110f);
						_instance._treePanel.Visible = FlowCoordinator.ShowSearchTreeUi;
						_instance._root.AddChild(_instance._treePanel, false, InternalMode.Disabled);
						}
						else
						{
							FlowCoordinator.ShowSearchTreeUi = false;
						}
						_instance._panel.GuiInput += _instance.OnPanelGuiInput;
						_instance._root.AddChild(_instance._panel, false, InternalMode.Disabled);
						sceneTree.Root.CallDeferred("add_child", _instance);
						Vector2 size = sceneTree.Root.GetVisibleRect().Size;
						float safeL, safeT, safeR, safeB;
						TryGetViewportSafeRect(size, out safeL, out safeT, out safeR, out safeB);
						float initX, initY;
						ComputeAnchoredPanelPosition(size.X, size.Y, isMobile ? 120f : 80f, isMobile ? 52f : 36f, isMobile, safeL, safeT, safeR, safeB, out initX, out initY);
						_instance._panel.Position = new Vector2(initX, initY);
						RegisterHotkeys();
						UpdateButtons();
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][UI] toggle-overlay-ready (CanvasLayer Layer=128, mobile={0}, pos={1:F0},{2:F0})", isMobile, initX, initY));
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][UI] toggle-overlay init error: " + ex);
			}
		}

		private static void RegisterHotkeys()
		{
			try
			{
				if (!_hotkeysRegistered)
				{
					if (IsSearchTreeDebugEnabled())
					{
						if (!InputMap.HasAction("aiteammate_toggle_search_tree_f6"))
						{
							InputMap.AddAction("aiteammate_toggle_search_tree_f6");
						}
						InputEventKey inputEventKey = new InputEventKey();
						inputEventKey.Keycode = Key.F6;
						InputMap.ActionAddEvent("aiteammate_toggle_search_tree_f6", inputEventKey);
					}
					if (!InputMap.HasAction("aiteammate_toggle_hold_kill_f9"))
					{
						InputMap.AddAction("aiteammate_toggle_hold_kill_f9");
					}
					InputEventKey inputEventKey2 = new InputEventKey();
					inputEventKey2.Keycode = Key.F9;
					InputMap.ActionAddEvent("aiteammate_toggle_hold_kill_f9", inputEventKey2);
					if (!InputMap.HasAction(HotkeyCoopSyncAction))
					{
						InputMap.AddAction(HotkeyCoopSyncAction);
					}
					InputEventKey inputEventKey3 = new InputEventKey();
					inputEventKey3.Keycode = Key.F10;
					InputMap.ActionAddEvent(HotkeyCoopSyncAction, inputEventKey3);
					if (!InputMap.HasAction(HotkeyReleaseAiTurnAction))
					{
						InputMap.AddAction(HotkeyReleaseAiTurnAction);
					}
					InputEventKey inputEventKey4 = new InputEventKey();
					inputEventKey4.Keycode = Key.F7;
					InputMap.ActionAddEvent(HotkeyReleaseAiTurnAction, inputEventKey4);
					if (!InputMap.HasAction(HotkeyBugReportAction))
					{
						InputMap.AddAction(HotkeyBugReportAction);
					}
					InputEventKey inputEventKey5 = new InputEventKey();
					inputEventKey5.Keycode = Key.F11;
					InputMap.ActionAddEvent(HotkeyBugReportAction, inputEventKey5);
					_hotkeysRegistered = true;
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][UI] RegisterHotkeys error: " + ex);
			}
		}

		private void OnPanelGuiInput(InputEvent @event)
		{
			InputEventMouseButton inputEventMouseButton = @event as InputEventMouseButton;
			if (inputEventMouseButton != null && inputEventMouseButton.ButtonIndex == MouseButton.Left)
			{
				if (inputEventMouseButton.Pressed)
				{
					_isDragging = true;
					_hasUserDragged = true;
					_dragOffset = inputEventMouseButton.GlobalPosition - _panel.Position;
				}
				else
				{
					_isDragging = false;
				}
			}
			InputEventMouseMotion inputEventMouseMotion = @event as InputEventMouseMotion;
			if (inputEventMouseMotion != null && _isDragging)
			{
				Vector2 position = inputEventMouseMotion.GlobalPosition - _dragOffset;
				ClampPanelPositionToViewport(position);
			}
			InputEventScreenTouch touch = @event as InputEventScreenTouch;
			if (touch != null)
			{
				if (touch.Pressed)
				{
					_isDragging = true;
					_dragOffset = touch.Position;
					_touchDragStartPanelPos = _panel.Position;
				}
				else
				{
					_isDragging = false;
				}
			}
			InputEventScreenDrag drag = @event as InputEventScreenDrag;
			if (drag != null && _isDragging)
			{
				Vector2 nextPos;
				bool crossed;
				ComputeTouchDragUpdate(
					_panel.Position,
					_dragOffset,
					drag.Position,
					_touchDragStartPanelPos,
					TouchDragThresholdPx,
					out nextPos,
					out crossed);
				ClampPanelPositionToViewport(nextPos);
				if (crossed)
				{
					_hasUserDragged = true;
				}
			}
		}

		internal static Vector2 SafeGetViewportSize(Control node)
		{
			if (node == null || !GodotObject.IsInstanceValid(node) || !node.IsInsideTree())
			{
				return Vector2.Zero;
			}
			return node.GetViewportRect().Size;
		}

		private void ClampPanelPositionToViewport(Vector2 position)
		{
			if (_panel == null) return;
			Vector2 vector = SafeGetViewportSize(_root);
			if (vector.X > 0f && vector.Y > 0f)
			{
				position.X = Math.Max(0f, Math.Min(position.X, Math.Max(0f, vector.X - _panel.Size.X)));
				position.Y = Math.Max(0f, Math.Min(position.Y, Math.Max(0f, vector.Y - _panel.Size.Y)));
			}
			_panel.Position = position;
		}

		private void RepositionPanelAnchored()
		{
			RepositionPanelAnchored(false);
		}

		private void RepositionPanelAnchored(bool force)
		{
			if (_hasUserDragged || _root == null || _panel == null)
			{
				return;
			}
			Vector2 size = SafeGetViewportSize(_root);
			if (size.X <= 100f || size.Y <= 100f)
			{
				return;
			}
			bool isMobile = FlowCoordinator.IsMobilePlatform();
			float safeL, safeT, safeR, safeB;
			TryGetViewportSafeRect(size, out safeL, out safeT, out safeR, out safeB);
			float panelW = (_panel.Size.X > 10f) ? _panel.Size.X : (isMobile ? 120f : 80f);
			float panelH = (_panel.Size.Y > 10f) ? _panel.Size.Y : (isMobile ? 52f : 36f);
			if (!force && !ShouldRecomputeAnchoredLayout(
				_hasAnchorLayoutCache,
				size.X, size.Y, _lastAnchorViewportSize.X, _lastAnchorViewportSize.Y,
				safeL, safeT, safeR, safeB,
				_lastAnchorSafeL, _lastAnchorSafeT, _lastAnchorSafeR, _lastAnchorSafeB,
				panelW, panelH, _lastAnchorPanelW, _lastAnchorPanelH,
				isMobile, _lastAnchorIsMobile))
			{
				return;
			}
			_hasAnchorLayoutCache = true;
			_lastAnchorViewportSize = size;
			_lastAnchorSafeL = safeL;
			_lastAnchorSafeT = safeT;
			_lastAnchorSafeR = safeR;
			_lastAnchorSafeB = safeB;
			_lastAnchorPanelW = panelW;
			_lastAnchorPanelH = panelH;
			_lastAnchorIsMobile = isMobile;
			float targetX, targetY;
			ComputeAnchoredPanelPosition(size.X, size.Y, panelW, panelH, isMobile, safeL, safeT, safeR, safeB, out targetX, out targetY);
			if (Math.Abs(_panel.Position.X - targetX) > 4f || Math.Abs(_panel.Position.Y - targetY) > 4f)
			{
				_panel.Position = new Vector2(targetX, targetY);
			}
		}

		public override void _Ready()
		{
			RepositionPanelAnchored(true);
		}

		private void ApplyCollapsedState()
		{
			bool waitingP1 = HumanFirstTurnGate.IsWaitingForP1;
			string compatNotice = ModCompatModalAndVoteGuard.ManualTakeoverNoticeText;
			if (_btnFold != null)
			{
				_btnFold.Text = (_isCollapsed ? "[+]" : "[-]");
			}
			if (_titleLabel != null)
			{
				_titleLabel.Text = (_isCollapsed ? (waitingP1 ? "AI [等先手·F7]" : "AI") : "AI队友 UI 开关");
			}
			if (_panelStyle != null)
			{
				_panelStyle.BgColor = new Color(0.08f, 0.1f, 0.16f, _isCollapsed ? 0.65f : 0.92f);
			}
			if (_btnSearchTree != null)
			{
				_btnSearchTree.Visible = !_isCollapsed;
			}
			if (_btnReviewPause != null)
			{
				_btnReviewPause.Visible = !_isCollapsed;
			}
			if (_btnHoldKill != null)
			{
				_btnHoldKill.Visible = !_isCollapsed;
			}
			if (_btnPerfMode != null)
			{
				_btnPerfMode.Visible = !_isCollapsed;
			}
			if (_btnCoopSyncMode != null)
			{
				_btnCoopSyncMode.Visible = !_isCollapsed;
			}
			if (_btnDeferTreasureRelicToHumans != null)
			{
				_btnDeferTreasureRelicToHumans.Visible = !_isCollapsed;
			}
			if (_btnReleaseAiTurn != null)
			{
				_btnReleaseAiTurn.Visible = waitingP1;
			}
			if (_btnManualPotion != null)
			{
				bool mpAllowed = ManualBotPotionCommand5_330.CanShowManualPotionUi();
				bool mpPending = ManualBotPotionCommand5_330.HasPendingUndoThrowSequence();
				double nowToastSec = LocalRoomRestartSlController.NowSeconds();
				bool toastActive = !string.IsNullOrEmpty(_manualPotionToastText) && nowToastSec < _manualPotionToastUntilSec;
				if (!toastActive && !string.IsNullOrEmpty(_manualPotionToastText))
				{
					_manualPotionToastText = "";
				}
				_lastManualPotionVisibleUi = mpAllowed;
				_lastManualPotionPendingUi = mpPending || toastActive;
				_btnManualPotion.Visible = !_isCollapsed && mpAllowed;
				if ((_isCollapsed || !mpAllowed) && _manualPotionMenuOpen)
				{
					CollapseManualPotionMenu(false);
				}
				if (_manualPotionMenuOpen)
				{
					_btnManualPotion.Text = "扔药水 ▾";
				}
				else if (mpPending)
				{
					_btnManualPotion.Text = "已撤回回合，正在投药...";
				}
				else if (toastActive)
				{
					_btnManualPotion.Text = _manualPotionToastText;
				}
				else
				{
					_btnManualPotion.Text = "扔药水 ▸";
				}
			}
			if (_btnBotNames != null)
			{
				bool bnAllowed = CanShowBotNamesUi();
				_lastBotNamesVisibleUi = bnAllowed;
				_btnBotNames.Visible = !_isCollapsed && bnAllowed;
				if ((_isCollapsed || !bnAllowed) && _botNamesPanelOpen)
				{
					_botNamesPanelOpen = false;
					if (_botNamesPanel != null && GodotObject.IsInstanceValid(_botNamesPanel))
					{
						_botNamesPanel.Visible = false;
					}
				}
				_btnBotNames.Text = _botNamesPanelOpen ? "AI 改名 ▾" : "AI 改名 ▸";
			}
			if (_btnLocalRoomRestart != null)
			{
				bool slAllowed = LocalDuoHost.CanShowLocalRoomRestartUi();
				_btnLocalRoomRestart.Visible = !_isCollapsed && slAllowed;
			}
			if (_btnForceTreasurePick != null)
			{
				_btnForceTreasurePick.Visible = LocalDuoHost.CanShowTreasureRescueUi();
			}
			if (_btnExportBugReport != null)
			{
				_btnExportBugReport.Visible = !_isCollapsed;
			}
			if (_modCompatHintLabel != null)
			{
				_modCompatHintLabel.Text = compatNotice;
				_modCompatHintLabel.Visible = !string.IsNullOrEmpty(compatNotice);
			}
			if (_panel != null)
			{
				_panel.ResetSize();
				if (!_hasUserDragged)
				{
					RepositionPanelAnchored(true);
				}
			}
		}

		private static bool CanShowBotNamesUi()
		{
			if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
			{
				return false;
			}
			return HybridRoomRoster.HasHybridRealMultiplayerBots() || LocalDuoHost.IsLocalDuoHostActive;
		}

		private static List<int> ResolveActiveBotSlotsForOverlay()
		{
			List<int> slots = new List<int>();
			if (HybridRoomRoster.HasHybridRealMultiplayerBots())
			{
				List<ulong> ids = HybridRoomRoster.GetRegisteredBotNetIds();
				for (int i = 0; i < ids.Count; i++)
				{
					int slot = HybridRoomRoster.GetBotSlotNumber(ids[i]);
					if (slot >= 1 && slot <= BotCustomNameStore.MaxSlots && !slots.Contains(slot))
					{
						slots.Add(slot);
					}
				}
			}
			else if (LocalDuoHost.IsLocalDuoHostActive)
			{
				IList<ulong> ids = LocalDuoHost.ResolveActiveBotNetIdsForUi();
				for (int i = 0; i < ids.Count && i < BotCustomNameStore.MaxSlots; i++)
				{
					int slot;
					if (BotCustomNameStore.TryResolveBotSlot(ids[i], out slot) && !slots.Contains(slot))
					{
						slots.Add(slot);
					}
				}
			}
			slots.Sort();
			return slots;
		}

		private void OnBotNamesTogglePressed()
		{
			try
			{
				if (!CanShowBotNamesUi())
				{
					_botNamesPanelOpen = false;
					if (_botNamesPanel != null && GodotObject.IsInstanceValid(_botNamesPanel)) _botNamesPanel.Visible = false;
					ApplyCollapsedState();
					return;
				}
				_botNamesPanelOpen = !_botNamesPanelOpen;
				if (_botNamesPanelOpen)
				{
					RebuildBotNamesInlinePanel();
				}
				if (_botNamesPanel != null && GodotObject.IsInstanceValid(_botNamesPanel))
				{
					_botNamesPanel.Visible = _botNamesPanelOpen;
				}
				ApplyCollapsedState();
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrint("[AiTeammate][UI] OnBotNamesTogglePressed error: " + ex.Message);
			}
		}

		private void RebuildBotNamesInlinePanel()
		{
			if (_botNamesVBox == null || !GodotObject.IsInstanceValid(_botNamesVBox)) return;
			_botNameEditSlots.Clear();
			_botNameEdits.Clear();
			int existingCount = _botNamesVBox.GetChildCount();
			for (int i = existingCount - 1; i >= 0; i--)
			{
				Node child = _botNamesVBox.GetChild(i);
				_botNamesVBox.RemoveChild(child);
				child.QueueFree();
			}

			List<int> activeSlots = ResolveActiveBotSlotsForOverlay();
			for (int i = 0; i < activeSlots.Count; i++)
			{
				int slot = activeSlots[i];
				HBoxContainer row = new HBoxContainer();
				row.AddThemeConstantOverride("separation", 4);
				Label lbl = new Label();
				lbl.Text = string.Format("#{0}", slot);
				lbl.CustomMinimumSize = new Vector2(24f, 0f);
				lbl.AddThemeFontSizeOverride("font_size", 12);
				row.AddChild(lbl, false, InternalMode.Disabled);

				LineEdit edit = new LineEdit();
				edit.CustomMinimumSize = new Vector2(118f, 0f);
				edit.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
				edit.MaxLength = BotCustomNameStore.MaxNameLength;
				edit.PlaceholderText = string.Format("AI #{0}", slot);
				edit.Text = BotCustomNameStore.GetCustomName(slot);
				edit.TextSubmitted += delegate(string submittedText)
				{
					CommitOverlayBotNames();
				};
				row.AddChild(edit, false, InternalMode.Disabled);
				_botNamesVBox.AddChild(row, false, InternalMode.Disabled);
				_botNameEditSlots.Add(slot);
				_botNameEdits.Add(edit);
			}

			HBoxContainer btnRow = new HBoxContainer();
			btnRow.AddThemeConstantOverride("separation", 6);
			Button saveBtn = new Button();
			saveBtn.Text = "保存";
			saveBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
			saveBtn.AddThemeFontSizeOverride("font_size", 12);
			saveBtn.FocusMode = Control.FocusModeEnum.None;
			saveBtn.Pressed += CommitOverlayBotNames;
			btnRow.AddChild(saveBtn, false, InternalMode.Disabled);

			Button resetBtn = new Button();
			resetBtn.Text = "重置";
			resetBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
			resetBtn.AddThemeFontSizeOverride("font_size", 12);
			resetBtn.FocusMode = Control.FocusModeEnum.None;
			resetBtn.Pressed += ResetOverlayBotNames;
			btnRow.AddChild(resetBtn, false, InternalMode.Disabled);
			_botNamesVBox.AddChild(btnRow, false, InternalMode.Disabled);
		}

		private void CommitOverlayBotNames()
		{
			try
			{
				for (int i = 0; i < _botNameEditSlots.Count && i < _botNameEdits.Count; i++)
				{
					LineEdit edit = _botNameEdits[i];
					if (edit == null || !GodotObject.IsInstanceValid(edit)) continue;
					int slot = _botNameEditSlots[i];
					BotCustomNameStore.SetCustomName(slot, edit.Text);
					edit.Text = BotCustomNameStore.GetCustomName(slot);
				}
				FlowCoordinator.SaveSettings("overlay-bot-names");
				BotNameplateRefresher.RefreshAllVisibleNameplates();
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrint("[AiTeammate][UI] CommitOverlayBotNames error: " + ex.Message);
			}
		}

		private void ResetOverlayBotNames()
		{
			try
			{
				for (int i = 0; i < _botNameEditSlots.Count && i < _botNameEdits.Count; i++)
				{
					int slot = _botNameEditSlots[i];
					BotCustomNameStore.SetCustomName(slot, "");
					LineEdit edit = _botNameEdits[i];
					if (edit != null && GodotObject.IsInstanceValid(edit))
					{
						edit.Text = "";
					}
				}
				FlowCoordinator.SaveSettings("overlay-bot-names-reset");
				BotNameplateRefresher.RefreshAllVisibleNameplates();
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrint("[AiTeammate][UI] ResetOverlayBotNames error: " + ex.Message);
			}
		}

		private void OnFoldPressed()
		{
			_isCollapsed = !_isCollapsed;
			if (_isCollapsed && _manualPotionMenuOpen)
			{
				CollapseManualPotionMenu(false);
			}
			ApplyCollapsedState();
		}

		private void ClearManualPotionListChildren()
		{
			if (_manualPotionListVBox == null) return;
			try
			{
				Node[] children = _manualPotionListVBox.GetChildren().ToArray();
				for (int i = 0; i < children.Length; i++)
				{
					Node child = children[i];
					if (child != null && GodotObject.IsInstanceValid(child))
					{
						_manualPotionListVBox.RemoveChild(child);
						child.QueueFree();
					}
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] ClearManualPotionListChildren error: " + ex.Message);
			}
		}

		private void CollapseManualPotionMenu(bool resizePanel)
		{
			_manualPotionMenuOpen = false;
			_manualPotionLevel = 0;
			_manualPotionSelectedBotNetId = 0UL;
			_manualPotionSelectedSlotIndex = -1;
			_manualPotionOpenCombatGen = -1;
			_manualPotionOpenInCombat = false;
			_manualPotionOpenRound = -1;
			_manualPotionOpenRoomRef = null;
			ClearManualPotionListChildren();
			if (_manualPotionStatusLabel != null)
			{
				_manualPotionStatusLabel.Text = "";
				_manualPotionStatusLabel.Visible = false;
			}
			if (_manualPotionPanel != null)
			{
				_manualPotionPanel.Visible = false;
			}
			if (_btnManualPotion != null)
			{
				_btnManualPotion.Text = "扔药水 ▸";
			}
			if (resizePanel && _panel != null)
			{
				_panel.ResetSize();
				if (!_hasUserDragged)
				{
					RepositionPanelAnchored(true);
				}
				else
				{
					ClampPanelPositionToViewport(_panel.Position);
				}
			}
		}

		private Button CreateManualPotionMenuButton(string text, bool disabled, Color? textColor)
		{
			bool isMobile = FlowCoordinator.IsMobilePlatform();
			float btnW, btnH;
			int fontSize, sep;
			GetManualPotionMenuMetrics(isMobile, out btnW, out btnH, out fontSize, out sep);
			Button btn = new Button();
			btn.Text = text ?? "";
			btn.CustomMinimumSize = new Vector2(btnW, btnH);
			btn.AddThemeFontSizeOverride("font_size", fontSize);
			btn.FocusMode = Control.FocusModeEnum.None;
			btn.MouseFilter = Control.MouseFilterEnum.Stop;
			btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
			btn.ClipText = true;
			btn.Disabled = disabled;
			if (disabled)
			{
				btn.AddThemeColorOverride("font_color", new Color(0.58f, 0.62f, 0.70f, 0.72f));
				btn.AddThemeColorOverride("font_disabled_color", new Color(0.58f, 0.62f, 0.70f, 0.72f));
			}
			else if (textColor.HasValue)
			{
				btn.AddThemeColorOverride("font_color", textColor.Value);
			}
			else
			{
				btn.AddThemeColorOverride("font_color", new Color(0.92f, 0.96f, 1f, 0.98f));
			}
			return btn;
		}

		private void FinalizeManualPotionPanelLayout(int itemCount, string noticeText)
		{
			bool isMobile = FlowCoordinator.IsMobilePlatform();
			float btnW, btnH;
			int fontSize, sep;
			GetManualPotionMenuMetrics(isMobile, out btnW, out btnH, out fontSize, out sep);
			if (_manualPotionListVBox != null)
			{
				_manualPotionListVBox.AddThemeConstantOverride("separation", sep);
			}
			if (_manualPotionStatusLabel != null)
			{
				bool hasNotice = !string.IsNullOrEmpty(noticeText);
				_manualPotionStatusLabel.Text = hasNotice ? noticeText : "";
				_manualPotionStatusLabel.CustomMinimumSize = new Vector2(btnW, 0f);
				_manualPotionStatusLabel.Visible = hasNotice;
			}
			if (_manualPotionScroll != null)
			{
				float safeVpHeight = 720f;
				try
				{
					Vector2 vpSize = SafeGetViewportSize(_root);
					if (vpSize.Y > 100f)
					{
						float safeL, safeT, safeR, safeB;
						TryGetViewportSafeRect(vpSize, out safeL, out safeT, out safeR, out safeB);
						float h = safeB - safeT;
						safeVpHeight = (h > 120f) ? h : vpSize.Y;
					}
				}
				catch (Exception exVp)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] viewport safe height probe error: " + exVp.Message);
				}
				float scrollH = ComputeManualPotionScrollHeight(safeVpHeight, itemCount, btnH, (float)sep);
				_manualPotionScroll.CustomMinimumSize = new Vector2(btnW + 10f, scrollH);
			}
			if (_manualPotionPanel != null)
			{
				_manualPotionPanel.Visible = true;
			}
			if (_btnManualPotion != null)
			{
				_btnManualPotion.Text = "扔药水 ▾";
			}
			if (_panel != null)
			{
				_panel.ResetSize();
				if (!_hasUserDragged)
				{
					RepositionPanelAnchored(true);
				}
				else
				{
					ClampPanelPositionToViewport(_panel.Position);
				}
			}
		}

		private void OnManualPotionRootPressed()
		{
			try
			{
				if (_manualPotionMenuOpen)
				{
					CollapseManualPotionMenu(true);
					return;
				}
				if (!ManualBotPotionCommand5_330.CanShowManualPotionUi())
				{
					CollapseManualPotionMenu(true);
					return;
				}
				ShowManualPotionLevel1(null);
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] OnManualPotionRootPressed error: " + ex.Message);
			}
		}

		private void CaptureManualPotionMenuContext()
		{
			int ctxGen;
			bool ctxInCombat;
			int ctxRound;
			object ctxRoom;
			ManualBotPotionCommand5_330.CaptureMenuContextTokens(out ctxGen, out ctxInCombat, out ctxRound, out ctxRoom);
			_manualPotionOpenCombatGen = ctxGen;
			_manualPotionOpenInCombat = ctxInCombat;
			_manualPotionOpenRound = ctxRound;
			_manualPotionOpenRoomRef = ctxRoom;
		}

		private void ShowManualPotionLevel1(string noticeText)
		{
			if (_manualPotionListVBox == null || !ManualBotPotionCommand5_330.CanShowManualPotionUi())
			{
				CollapseManualPotionMenu(true);
				return;
			}
			_manualPotionMenuOpen = true;
			_manualPotionLevel = 1;
			_manualPotionSelectedBotNetId = 0UL;
			_manualPotionSelectedSlotIndex = -1;
			CaptureManualPotionMenuContext();
			ClearManualPotionListChildren();

			List<ManualBotSlotInfo> bots = ManualBotPotionCommand5_330.QueryManagedBotSlots();
			int itemCount = 0;
			if (bots == null || bots.Count == 0)
			{
				Button emptyBtn = CreateManualPotionMenuButton("(暂无托管AI)", true, null);
				_manualPotionListVBox.AddChild(emptyBtn, false, InternalMode.Disabled);
				itemCount = 1;
			}
			else
			{
				for (int i = 0; i < bots.Count; i++)
				{
					ManualBotSlotInfo info = bots[i];
					if (info == null) continue;
					Color? slotColor = (!info.Disabled && info.IsEndedTurn && info.CanUnEndTurn)
						? (Color?)new Color(1f, 0.90f, 0.65f, 0.98f)
						: null;
					Button btn = CreateManualPotionMenuButton(info.ButtonText, info.Disabled, slotColor);
					if (!info.Disabled)
					{
						ulong capturedBotNetId = info.BotNetId;
						btn.Pressed += delegate { ShowManualPotionLevel2(capturedBotNetId, null); };
					}
					_manualPotionListVBox.AddChild(btn, false, InternalMode.Disabled);
					itemCount++;
				}
			}
			FinalizeManualPotionPanelLayout(itemCount, noticeText);
		}

		private void ShowManualPotionLevel2(ulong botNetId, string noticeText)
		{
			if (_manualPotionListVBox == null || !ManualBotPotionCommand5_330.CanShowManualPotionUi())
			{
				CollapseManualPotionMenu(true);
				return;
			}
			_manualPotionMenuOpen = true;
			_manualPotionLevel = 2;
			_manualPotionSelectedBotNetId = botNetId;
			_manualPotionSelectedSlotIndex = -1;
			CaptureManualPotionMenuContext();
			ClearManualPotionListChildren();

			int itemCount = 0;
			Button backBtn = CreateManualPotionMenuButton("‹ 返回", false, new Color(0.75f, 0.86f, 1f, 0.95f));
			backBtn.Pressed += delegate { ShowManualPotionLevel1(null); };
			_manualPotionListVBox.AddChild(backBtn, false, InternalMode.Disabled);
			itemCount++;

			List<ManualBotPotionSlotInfo> potions = ManualBotPotionCommand5_330.QueryBotPotions(botNetId);
			if (potions == null || potions.Count == 0)
			{
				Button emptyBtn = CreateManualPotionMenuButton("(当前无药水)", true, null);
				_manualPotionListVBox.AddChild(emptyBtn, false, InternalMode.Disabled);
				itemCount++;
			}
			else
			{
				for (int i = 0; i < potions.Count; i++)
				{
					ManualBotPotionSlotInfo pot = potions[i];
					if (pot == null) continue;
					Button btn = CreateManualPotionMenuButton(pot.ButtonText, pot.Disabled, new Color(0.78f, 0.98f, 0.85f, 0.98f));
					if (!pot.Disabled)
					{
						ulong capBotId = botNetId;
						int capSlot = pot.SlotIndex;
						btn.Pressed += delegate { ShowManualPotionLevel3(capBotId, capSlot, null); };
					}
					_manualPotionListVBox.AddChild(btn, false, InternalMode.Disabled);
					itemCount++;
				}
			}
			FinalizeManualPotionPanelLayout(itemCount, noticeText);
		}

		private void ShowManualPotionLevel3(ulong botNetId, int slotIndex, string noticeText)
		{
			if (_manualPotionListVBox == null || !ManualBotPotionCommand5_330.CanShowManualPotionUi())
			{
				CollapseManualPotionMenu(true);
				return;
			}
			_manualPotionMenuOpen = true;
			_manualPotionLevel = 3;
			_manualPotionSelectedBotNetId = botNetId;
			_manualPotionSelectedSlotIndex = slotIndex;
			CaptureManualPotionMenuContext();
			ClearManualPotionListChildren();

			int itemCount = 0;
			ulong capBackBotId = botNetId;
			Button backBtn = CreateManualPotionMenuButton("‹ 返回", false, new Color(0.75f, 0.86f, 1f, 0.95f));
			backBtn.Pressed += delegate { ShowManualPotionLevel2(capBackBotId, null); };
			_manualPotionListVBox.AddChild(backBtn, false, InternalMode.Disabled);
			itemCount++;

			string targetFailReason;
			List<ManualPotionTargetOption> targets = ManualBotPotionCommand5_330.QueryPotionTargets(botNetId, slotIndex, out targetFailReason);
			if (targets == null || targets.Count == 0)
			{
				string reasonLabel = string.IsNullOrEmpty(targetFailReason) ? "(无可用目标)" : string.Format("({0})", targetFailReason);
				Button emptyBtn = CreateManualPotionMenuButton(reasonLabel, true, null);
				_manualPotionListVBox.AddChild(emptyBtn, false, InternalMode.Disabled);
				itemCount++;
			}
			else
			{
				for (int i = 0; i < targets.Count; i++)
				{
					ManualPotionTargetOption opt = targets[i];
					if (opt == null) continue;
					Color accent = opt.TargetEnemyCombatId.HasValue
						? new Color(1f, 0.72f, 0.62f, 0.98f)
						: new Color(0.65f, 0.98f, 0.72f, 0.98f);
					Button btn = CreateManualPotionMenuButton(opt.Label, false, accent);
					ulong capBotId = botNetId;
					int capSlot = slotIndex;
					ulong? capPlayerId = opt.TargetPlayerNetId;
					uint? capEnemyId = opt.TargetEnemyCombatId;
					btn.Pressed += delegate { OnManualPotionTargetClicked(capBotId, capSlot, capPlayerId, capEnemyId); };
					_manualPotionListVBox.AddChild(btn, false, InternalMode.Disabled);
					itemCount++;
				}
			}
			FinalizeManualPotionPanelLayout(itemCount, noticeText);
		}

		private void OnManualPotionTargetClicked(ulong botNetId, int slotIndex, ulong? targetPlayerNetId, uint? targetEnemyCombatId)
		{
			try
			{
				string failReason;
				bool startedUndoSequence;
				bool ok = ManualBotPotionCommand5_330.TryExecuteManualBotPotion(
					botNetId,
					slotIndex,
					targetPlayerNetId,
					targetEnemyCombatId,
					out failReason,
					out startedUndoSequence);
				if (ok)
				{
					if (startedUndoSequence)
					{
						_manualPotionToastText = "已撤回回合，正在投药...";
						_manualPotionToastUntilSec = LocalRoomRestartSlController.NowSeconds() + 2.5;
					}
					CollapseManualPotionMenu(true);
					if (startedUndoSequence)
					{
						UpdateButtons();
					}
				}
				else
				{
					string msg = string.IsNullOrEmpty(failReason) ? "当前无法使用" : failReason;
					if (_manualPotionLevel == 3)
					{
						ShowManualPotionLevel3(botNetId, slotIndex, msg);
					}
					else if (_manualPotionLevel == 2)
					{
						ShowManualPotionLevel2(botNetId, msg);
					}
					else
					{
						ShowManualPotionLevel1(msg);
					}
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] OnManualPotionTargetClicked error: " + ex.Message);
				CollapseManualPotionMenu(true);
			}
		}

		private void OnTreeFoldPressed()
		{
			_treeCollapsed = !_treeCollapsed;
			if (_treeFoldBtn != null)
			{
				_treeFoldBtn.Text = (_treeCollapsed ? "[+]" : "[-]");
			}
			if (_treeScroll != null)
			{
				_treeScroll.Visible = !_treeCollapsed;
			}
			if (_treeBodyLabel != null)
			{
				_treeBodyLabel.Visible = !_treeCollapsed;
			}
		}

		private void OnTreeSwitchActorPressed()
		{
			if (_treeSelectedActor == "DUO")
			{
				_treeSelectedActor = "P1";
			}
			else if (_treeSelectedActor == "P1")
			{
				_treeSelectedActor = "P2";
			}
			else if (_treeSelectedActor == "P2")
			{
				_treeSelectedActor = "AUTO";
			}
			else
			{
				_treeSelectedActor = "DUO";
			}
			if (_treeSwitchActorBtn != null)
			{
				_treeSwitchActorBtn.Text = _treeSelectedActor;
			}
			RefreshSearchTreeUi();
		}

		private void OnTreeApprovePressed()
		{
			FlowCoordinator.ApproveCurrentCombatReview(null, "click-tree-approve");
			RefreshSearchTreeUi();
		}

		private void OnTreeApproveAllPressed()
		{
			FlowCoordinator.ApproveEntireCombatReview(null, "click-tree-approve-all");
			RefreshSearchTreeUi();
		}

		private void OnTreeRecomputePressed()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				if (combatState != null)
				{
					FlowCoordinator.RecomputeCombatReviewPreview(combatState);
				}
			}
			catch
			{
			}
			RefreshSearchTreeUi();
		}

		private void OnTreePanelGuiInput(InputEvent @event)
		{
			InputEventMouseButton inputEventMouseButton = @event as InputEventMouseButton;
			if (inputEventMouseButton != null && inputEventMouseButton.ButtonIndex == MouseButton.Left)
			{
				if (inputEventMouseButton.Pressed)
				{
					_treeDragging = true;
					_treeDragOffset = inputEventMouseButton.GlobalPosition - _treePanel.Position;
				}
				else
				{
					_treeDragging = false;
				}
			}
			InputEventMouseMotion inputEventMouseMotion = @event as InputEventMouseMotion;
			if (inputEventMouseMotion != null && _treeDragging && _treePanel != null)
			{
				Vector2 position = inputEventMouseMotion.GlobalPosition - _treeDragOffset;
				Vector2 vector = SafeGetViewportSize(_root);
				if (vector.X > 0f && vector.Y > 0f)
				{
					position.X = Math.Max(0f, Math.Min(position.X, vector.X - _treePanel.Size.X));
					position.Y = Math.Max(0f, Math.Min(position.Y, vector.Y - _treePanel.Size.Y));
				}
				_treePanel.Position = position;
			}
		}

		public static void UpdateButtons()
		{
			if (_instance == null)
			{
				return;
			}
			if (_instance._btnSearchTree != null)
			{
				_instance._btnSearchTree.Text = (FlowCoordinator.ShowSearchTreeUi ? "搜索树 UI: 显示 [F6]" : "搜索树 UI: 隐藏 [F6]");
			}
			if (_instance._btnReviewPause != null)
			{
				if (FlowCoordinator.CurrentReviewMode == FlowCoordinator.CombatReviewMode.FirstRoundOnly)
				{
					_instance._btnReviewPause.Text = "审阅模式: 首回合";
				}
				else if (FlowCoordinator.CurrentReviewMode == FlowCoordinator.CombatReviewMode.EveryRound)
				{
					_instance._btnReviewPause.Text = "审阅模式: 每回合";
				}
				else
				{
					_instance._btnReviewPause.Text = "审阅模式: 关";
				}
			}
			if (_instance._btnHoldKill != null)
			{
				bool holdKillEnabled = TurnCoordinator.HoldKillEnabled;
				_instance._btnHoldKill.Text = (holdKillEnabled ? "禁杀模式: 开 [F9]" : "禁杀模式: 关 [F9]");
				_instance._btnHoldKill.AddThemeColorOverride("font_color", holdKillEnabled ? new Color(1f, 0.38f, 0.32f) : new Color(0.88f, 0.92f, 0.98f, 0.95f));
			}
			if (_instance._btnPerfMode != null)
			{
				bool hiPerf = FlowCoordinator.HighPerformanceCombatAi;
				_instance._btnPerfMode.Text = (hiPerf ? "算力: 高性能" : "算力: 流畅");
				_instance._btnPerfMode.AddThemeColorOverride("font_color", hiPerf ? new Color(0.45f, 0.92f, 0.72f) : new Color(0.95f, 0.82f, 0.45f));
			}
			if (_instance._btnCoopSyncMode != null)
			{
				bool seqOn = FlowCoordinator.SequentialBotTurn;
				bool isMobileUi = FlowCoordinator.IsMobilePlatform();
				_instance._btnCoopSyncMode.Text = isMobileUi
					? (seqOn ? "顺序出牌: 开" : "顺序出牌: 关")
					: (seqOn ? "顺序出牌: 开 [F10]" : "顺序出牌: 关 [F10]");
				_instance._btnCoopSyncMode.AddThemeColorOverride("font_color", seqOn ? new Color(1f, 0.82f, 0.35f) : new Color(0.75f, 0.9f, 1f, 0.95f));
			}
			if (_instance._btnDeferTreasureRelicToHumans != null)
			{
				bool deferOn = FlowCoordinator.DeferTreasureRelicToHumans;
				_instance._btnDeferTreasureRelicToHumans.Text = (deferOn ? "宝箱让选: 开" : "宝箱让选: 关");
				_instance._btnDeferTreasureRelicToHumans.AddThemeColorOverride("font_color", deferOn ? new Color(0.45f, 0.92f, 0.72f) : new Color(0.88f, 0.92f, 0.98f, 0.95f));
			}
			if (_instance._btnReleaseAiTurn != null)
			{
				bool waitingP1 = HumanFirstTurnGate.IsWaitingForP1;
				_instance._btnReleaseAiTurn.Visible = waitingP1;
				_instance._btnReleaseAiTurn.AddThemeColorOverride("font_color", new Color(0.45f, 1f, 0.55f));
			}
			if (_instance._btnLocalRoomRestart != null)
			{
				double nowSec = LocalRoomRestartSlController.NowSeconds();
				bool slAllowed = LocalDuoHost.CanShowLocalRoomRestartUi();
				LocalSlState slState = LocalRoomRestartSlController.State;
				string slText = LocalRoomRestartSlController.GetButtonText(nowSec);
				bool slDisabled = LocalRoomRestartSlController.IsButtonDisabled(nowSec);
				slState = LocalRoomRestartSlController.State;
				_instance._btnLocalRoomRestart.Visible = !_instance._isCollapsed && slAllowed;
				_instance._btnLocalRoomRestart.Text = slText;
				_instance._btnLocalRoomRestart.Disabled = slDisabled;
				Color slColor = new Color(0.88f, 0.92f, 0.98f, 0.95f);
				if (slState == LocalSlState.ArmedConfirm)
				{
					slColor = new Color(1f, 0.62f, 0.25f);
				}
				else if (slState == LocalSlState.NoSaveNotice)
				{
					slColor = new Color(1f, 0.45f, 0.45f);
				}
				else if (slState == LocalSlState.Reloading)
				{
					slColor = new Color(0.75f, 0.85f, 0.95f);
				}
				_instance._btnLocalRoomRestart.AddThemeColorOverride("font_color", slColor);
				_instance._lastLocalSlStateUi = slState;
				_instance._lastLocalSlVisibleUi = slAllowed;
			}
			if (_instance._btnForceTreasurePick != null)
			{
				bool rescueAllowed = LocalDuoHost.CanShowTreasureRescueUi();
				_instance._btnForceTreasurePick.Visible = rescueAllowed;
				_instance._btnForceTreasurePick.AddThemeColorOverride("font_color", new Color(1f, 0.78f, 0.28f));
				_instance._lastTreasureRescueVisibleUi = rescueAllowed;
			}
			_instance.ApplyCollapsedState();
			if (_instance._treePanel != null)
			{
				_instance._treePanel.Visible = FlowCoordinator.ShowSearchTreeUi;
			}
		}

		public static void ToggleHoldKill(string source)
		{
			TurnCoordinator.HoldKillEnabled = !TurnCoordinator.HoldKillEnabled;
			GD.Print(string.Format("[AiTeammate][UI] hold-kill={0} source={1}", TurnCoordinator.HoldKillEnabled, source));
			UpdateButtons();
		}

		private static void OnHoldKillPressed()
		{
			ToggleHoldKill("click-hold-kill-btn");
		}

		public static void ToggleHighPerformanceCombatAi(string source)
		{
			FlowCoordinator.HighPerformanceCombatAi = !FlowCoordinator.HighPerformanceCombatAi;
			FlowCoordinator.HighPerformanceCombatAiExplicitlySet = true;
			FlowCoordinator.SaveSettings(source);
			BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][UI] perf-mode={0} source={1}", FlowCoordinator.HighPerformanceCombatAi ? "high" : "smooth", source));
			UpdateButtons();
		}

		private static void OnPerfModePressed()
		{
			ToggleHighPerformanceCombatAi("click-perf-mode-btn");
		}

		public static void ToggleCoopWaitForHumanFirst(string source)
		{
			bool next = HumanFirstTurnGate.ToggleWaitForHumanFirst(source);
			FlowCoordinator.SaveSettings(source);
			GD.Print(string.Format("[AiTeammate][UI] coop-mode={0} source={1}", next ? "wait_for_human_first" : "sync", source));
			UpdateButtons();
		}

		private static void OnCoopSyncModePressed()
		{
			ToggleCoopWaitForHumanFirst("click-coop-sync-btn");
		}

		public static void ToggleUnknownModEventSafeFallback(string source)
		{
			FlowCoordinator.UnknownModEventSafeFallback = !FlowCoordinator.UnknownModEventSafeFallback;
			FlowCoordinator.SaveSettings(source);
			BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][UI] mod-event-fallback={0} source={1}", FlowCoordinator.UnknownModEventSafeFallback ? "on" : "off", source ?? "unknown"));
			UpdateButtons();
		}

		public static void ToggleDeferTreasureRelicToHumans(string source)
		{
			FlowCoordinator.DeferTreasureRelicToHumans = !FlowCoordinator.DeferTreasureRelicToHumans;
			FlowCoordinator.SaveSettings(source);
			BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][UI] defer-treasure-relic={0} source={1}", FlowCoordinator.DeferTreasureRelicToHumans ? "on" : "off", source ?? "unknown"));
			UpdateButtons();
		}

		private static void OnDeferTreasureRelicToHumansPressed()
		{
			ToggleDeferTreasureRelicToHumans("click-defer-treasure-relic-btn");
		}

		public static void ReleaseHumanFirstAiTurn(string source)
		{
			int round = -1;
			try
			{
				CombatManager cm = CombatManager.Instance;
				CombatState cs = (cm != null) ? cm.DebugOnlyGetState() : null;
				if (cs != null) round = cs.RoundNumber;
			}
			catch { }
			int gen = ReloadGenerationWatchdog5_262.CombatGen;
			bool changed = HumanFirstTurnGate.ReleaseForCurrentRound(round, gen, source ?? "manual-release");
			GD.Print(string.Format("[AiTeammate][Coop] human-first-release round={0} gen={1} changed={2} source={3}", round, gen, changed, source ?? "unknown"));
			UpdateButtons();
		}

		private static void OnReleaseAiTurnPressed()
		{
			ReleaseHumanFirstAiTurn("click-release-ai-turn-btn");
		}

		private static void OnLocalRoomRestartPressed()
		{
			try
			{
				double nowSec = LocalRoomRestartSlController.NowSeconds();
				bool canTrigger = LocalDuoHost.CanShowLocalRoomRestartUi();
				bool hasSave = canTrigger && LocalDuoHost.HasValidLocalSlSave();
				string statusText;
				bool shouldTrigger;
				LocalRoomRestartSlController.OnClick(nowSec, canTrigger, hasSave, out statusText, out shouldTrigger);
				if (shouldTrigger)
				{
					string failReason;
					if (!LocalDuoHost.TryTriggerLocalRoomRestartSL(out failReason))
					{
						LocalRoomRestartSlController.NotifyReloadFailed(failReason ?? "trigger-failed");
					}
				}
				UpdateButtons();
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] OnLocalRoomRestartPressed error: " + ex.Message);
				LocalRoomRestartSlController.NotifyReloadFailed(ex.GetType().Name);
				UpdateButtons();
			}
		}

		private static void OnForceTreasurePickPressed()
		{
			try
			{
				string summary;
				LocalDuoHost.TryTriggerManualTreasureRescue(out summary);
				UpdateButtons();
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrint("[AiTeammate][TreasureDiag] OnForceTreasurePickPressed error: " + ex.Message);
			}
		}

		public static void TriggerBugReportExport(string source)
		{
			try
			{
				string exportedPath;
				string statusReason;
				bool ok = BugReportBundler.TryTriggerBugReport(source ?? "unknown", true, out exportedPath, out statusReason);
				if (_instance != null && GodotObject.IsInstanceValid(_instance) && _instance._btnExportBugReport != null)
				{
					if (ok)
					{
						_instance._bugReportToastRemainingSec = 3.0;
						_instance._btnExportBugReport.Text = "已导出至桌面 ✓";
						_instance._btnExportBugReport.AddThemeColorOverride("font_color", new Color(0.45f, 1f, 0.55f));
					}
					else if (!string.Equals(statusReason, "cooldown", StringComparison.Ordinal))
					{
						_instance._bugReportToastRemainingSec = 3.0;
						_instance._btnExportBugReport.Text = "导出失败";
						_instance._btnExportBugReport.AddThemeColorOverride("font_color", new Color(1f, 0.45f, 0.45f));
					}
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrint("[AiTeammate][BugReport] TriggerBugReportExport error: " + ex.Message);
			}
		}

		private static void OnExportBugReportPressed()
		{
			TriggerBugReportExport("click-btn");
		}

		public static void ToggleReviewPause(string source)
		{
			if (!IsReviewUiDebugEnabled())
			{
				FlowCoordinator.CurrentReviewMode = FlowCoordinator.CombatReviewMode.Off;
				return;
			}
			if (FlowCoordinator.CurrentReviewMode == FlowCoordinator.CombatReviewMode.Off)
			{
				FlowCoordinator.CurrentReviewMode = FlowCoordinator.CombatReviewMode.FirstRoundOnly;
			}
			else if (FlowCoordinator.CurrentReviewMode == FlowCoordinator.CombatReviewMode.FirstRoundOnly)
			{
				FlowCoordinator.CurrentReviewMode = FlowCoordinator.CombatReviewMode.EveryRound;
			}
			else
			{
				FlowCoordinator.CurrentReviewMode = FlowCoordinator.CombatReviewMode.Off;
				FlowCoordinator.ApproveEntireCombatReview(null, source + "-disabled");
			}
			FlowCoordinator.SaveSettings(source);
			UpdateButtons();
			if (_instance != null)
			{
				_instance.RefreshSearchTreeUi();
			}
		}

		private static void OnReviewPausePressed()
		{
			ToggleReviewPause("click-review-pause-btn");
		}

		public static void ToggleSearchTreeUi(string source)
		{
			if (!IsSearchTreeDebugEnabled())
			{
				FlowCoordinator.ShowSearchTreeUi = false;
				return;
			}
			FlowCoordinator.ShowSearchTreeUi = !FlowCoordinator.ShowSearchTreeUi;
			FlowCoordinator.SaveSettings(source);
			UpdateButtons();
		}

		private static void OnSearchTreePressed()
		{
			ToggleSearchTreeUi("click-search-tree-btn");
		}

		private static string ResolveAutoActorTag()
		{
			CombatState combatState = _lastObservedTreeCombatRef;
			if (combatState == null)
			{
				try
				{
					combatState = ((CombatManager.Instance != null) ? CombatManager.Instance.DebugOnlyGetState() : null);
				}
				catch
				{
					combatState = null;
				}
			}
			if (combatState != null && combatState.Players != null && combatState.Players.Count > 0)
			{
				Player player = combatState.Players[0];
				Player player2 = ((combatState.Players.Count >= 2) ? combatState.Players[combatState.Players.Count - 1] : null);
				bool flag = player != null && player.Creature != null && player.Creature.IsAlive && player.Creature.CurrentHp > 0;
				if (flag && player.PlayerCombatState != null && player.PlayerCombatState.Hand != null && player.PlayerCombatState.Hand.Cards != null && player.PlayerCombatState.Hand.Cards.Count > 0 && player.PlayerCombatState.Energy > 0)
				{
					return "P1";
				}
				bool flag2 = player2 != null && player2.Creature != null && player2.Creature.IsAlive && player2.Creature.CurrentHp > 0;
				if (flag2 && player2.PlayerCombatState != null && player2.PlayerCombatState.Hand != null && player2.PlayerCombatState.Hand.Cards != null && player2.PlayerCombatState.Hand.Cards.Count > 0 && player2.PlayerCombatState.Energy > 0)
				{
					return "P2";
				}
				if (flag)
				{
					return "P1";
				}
				if (flag2)
				{
					return "P2";
				}
			}
			SearchTreeDebugSnapshot isolatedActorSnapshot = GetIsolatedActorSnapshot("P1");
			SearchTreeDebugSnapshot isolatedActorSnapshot2 = GetIsolatedActorSnapshot("P2");
			if (isolatedActorSnapshot != null && !isolatedActorSnapshot.IsDead && !isolatedActorSnapshot.IsEndedOrDead && isolatedActorSnapshot.TopLines.Count > 0)
			{
				return "P1";
			}
			if (isolatedActorSnapshot2 != null && !isolatedActorSnapshot2.IsDead && !isolatedActorSnapshot2.IsEndedOrDead && isolatedActorSnapshot2.TopLines.Count > 0)
			{
				return "P2";
			}
			if (isolatedActorSnapshot != null && !isolatedActorSnapshot.IsDead)
			{
				return "P1";
			}
			if (isolatedActorSnapshot2 != null && !isolatedActorSnapshot2.IsDead)
			{
				return "P2";
			}
			return (isolatedActorSnapshot != null) ? "P1" : "P2";
		}

		public static SearchTreeDebugSnapshot GetIsolatedActorSnapshot(string actorTag)
		{
			if (string.IsNullOrEmpty(actorTag))
			{
				return null;
			}
			CombatState combatState = _lastObservedTreeCombatRef;
			if (combatState == null)
			{
				try
				{
					combatState = ((CombatManager.Instance != null) ? CombatManager.Instance.DebugOnlyGetState() : null);
				}
				catch
				{
					combatState = null;
				}
			}
			int num = ((combatState != null) ? combatState.RoundNumber : 0);
			SearchTreeDebugSnapshot value = null;
			SearchTreeDebugSnapshot value2 = null;
			NativeTacticalRlEngine.LatestSnapshotByPlayer.TryGetValue(actorTag, out value);
			NativeTacticalRlEngine.LastNonEmptySnapshotByPlayer.TryGetValue(actorTag, out value2);
			if (combatState != null)
			{
				if (value != null && value.CombatRef != null && !object.ReferenceEquals(value.CombatRef, combatState))
				{
					value = null;
				}
				if (value2 != null && value2.CombatRef != null && !object.ReferenceEquals(value2.CombatRef, combatState))
				{
					value2 = null;
				}
			}
			if (value != null && value.IsDead)
			{
				return value;
			}
			if (num > 0 && value2 != null && num > value2.RoundNumber && (value == null || value.RoundNumber < num))
			{
				SearchTreeDebugSnapshot searchTreeDebugSnapshot = ((value != null) ? value : value2);
				SearchTreeDebugSnapshot searchTreeDebugSnapshot2 = new SearchTreeDebugSnapshot();
				searchTreeDebugSnapshot2.CombatRef = combatState ?? searchTreeDebugSnapshot.CombatRef;
				searchTreeDebugSnapshot2.ActorTag = actorTag;
				searchTreeDebugSnapshot2.CharacterId = searchTreeDebugSnapshot.CharacterId;
				searchTreeDebugSnapshot2.CharacterTitle = searchTreeDebugSnapshot.CharacterTitle;
				searchTreeDebugSnapshot2.RoundNumber = num;
				searchTreeDebugSnapshot2.Energy = searchTreeDebugSnapshot.Energy;
				searchTreeDebugSnapshot2.RemainingEnergy = searchTreeDebugSnapshot.RemainingEnergy;
				searchTreeDebugSnapshot2.Stars = searchTreeDebugSnapshot.Stars;
				searchTreeDebugSnapshot2.OstyAlive = searchTreeDebugSnapshot.OstyAlive;
				searchTreeDebugSnapshot2.OstyHp = searchTreeDebugSnapshot.OstyHp;
				searchTreeDebugSnapshot2.TotalEnemyDoom = searchTreeDebugSnapshot.TotalEnemyDoom;
				searchTreeDebugSnapshot2.PhaseStatus = "R" + num + " 抽牌准备中...";
				searchTreeDebugSnapshot2.StatusNote = "R" + num + " 抽牌准备中...";
				searchTreeDebugSnapshot2.EnemySummaryText = ((combatState == null) ? searchTreeDebugSnapshot.EnemySummaryText : ((value != null) ? value.EnemySummaryText : searchTreeDebugSnapshot.EnemySummaryText));
				searchTreeDebugSnapshot2.ActorPowersSummaryText = searchTreeDebugSnapshot.ActorPowersSummaryText;
				searchTreeDebugSnapshot2.EnemyPowersExplainText = searchTreeDebugSnapshot.EnemyPowersExplainText;
				searchTreeDebugSnapshot2.CapturedAtTicks = DateTime.UtcNow.Ticks;
				return searchTreeDebugSnapshot2;
			}
			if (value2 != null && (value == null || (object.ReferenceEquals(value2.CombatRef, value.CombatRef) && value2.RoundNumber == value.RoundNumber)))
			{
				SearchTreeDebugSnapshot searchTreeDebugSnapshot3 = value2.CloneForDisplay();
				if (value != null)
				{
					searchTreeDebugSnapshot3.RemainingEnergy = value.RemainingEnergy;
					searchTreeDebugSnapshot3.Stars = value.Stars;
					searchTreeDebugSnapshot3.OstyAlive = value.OstyAlive;
					searchTreeDebugSnapshot3.OstyHp = value.OstyHp;
					searchTreeDebugSnapshot3.TotalEnemyDoom = value.TotalEnemyDoom;
					if (!string.IsNullOrEmpty(value.PhaseStatus))
					{
						searchTreeDebugSnapshot3.PhaseStatus = value.PhaseStatus;
					}
					if (!string.IsNullOrEmpty(value.EnemySummaryText))
					{
						searchTreeDebugSnapshot3.EnemySummaryText = value.EnemySummaryText;
					}
					if (!string.IsNullOrEmpty(value.ActorPowersSummaryText))
					{
						searchTreeDebugSnapshot3.ActorPowersSummaryText = value.ActorPowersSummaryText;
					}
					if (!string.IsNullOrEmpty(value.EnemyPowersExplainText))
					{
						searchTreeDebugSnapshot3.EnemyPowersExplainText = value.EnemyPowersExplainText;
					}
					if (value.IsEndedOrDead && !value.IsDead)
					{
						searchTreeDebugSnapshot3.IsEndedOrDead = true;
						searchTreeDebugSnapshot3.StatusNote = (string.IsNullOrEmpty(value.StatusNote) ? "[本回合行动已完成]" : value.StatusNote);
					}
					else
					{
						searchTreeDebugSnapshot3.IsEndedOrDead = false;
						searchTreeDebugSnapshot3.StatusNote = "";
					}
				}
				return searchTreeDebugSnapshot3;
			}
			return value;
		}

		public static string FormatSnapshotBlockText(SearchTreeDebugSnapshot snap)
		{
			if (snap == null)
			{
				return "";
			}
			StringBuilder stringBuilder = new StringBuilder();
			AppendSnapshotBlock(stringBuilder, snap);
			return stringBuilder.ToString().TrimEnd();
		}

		public static void TryComputeLiveTreeSnapshotsForState(CombatState cs, bool isPlayPhase)
		{
			try
			{
				if (cs == null || cs.Players == null || cs.Enemies == null)
				{
					if (_lastObservedTreeCombatRef != null || NativeTacticalRlEngine.LatestSnapshot != null || NativeTacticalRlEngine.LatestSnapshotByPlayer.Count > 0)
					{
						_lastObservedTreeCombatRef = null;
						_lastTreePhaseStatus = "";
						NativeTacticalRlEngine.ResetForNewBattle();
						FlowCoordinator.ResetCombatReviewState();
					}
					return;
				}
				bool flag = false;
				for (int i = 0; i < cs.Enemies.Count; i++)
				{
					Creature creature = cs.Enemies[i];
					if (creature != null && creature.IsAlive && creature.CurrentHp > 0)
					{
						flag = true;
						break;
					}
				}
				if (!flag)
				{
					_lastTreePhaseStatus = "战斗已结束";
					for (int j = 0; j < cs.Players.Count; j++)
					{
						Player player = cs.Players[j];
						if (player != null)
						{
							string key = (((cs.Players.Count >= 2 && j == 0) || player.NetId == 1) ? "P1" : "P2");
							SearchTreeDebugSnapshot value = null;
							if (NativeTacticalRlEngine.LatestSnapshotByPlayer.TryGetValue(key, out value) && value != null)
							{
								NativeTacticalRlEngine.SyncSnapshotLiveMetrics(value, cs, player, "战斗已结束");
							}
							SearchTreeDebugSnapshot value2 = null;
							if (NativeTacticalRlEngine.LastNonEmptySnapshotByPlayer.TryGetValue(key, out value2) && value2 != null && !object.ReferenceEquals(value2, value))
							{
								NativeTacticalRlEngine.SyncSnapshotLiveMetrics(value2, cs, player, "战斗已结束");
							}
						}
					}
					return;
				}
				if (!object.ReferenceEquals(cs, _lastObservedTreeCombatRef))
				{
					_lastObservedTreeCombatRef = cs;
					NativeTacticalRlEngine.ResetForNewBattle();
				}
				NativeTacticalRlEngine.EnsureRoundTracked(cs);
				if (FlowCoordinator.CombatReviewPauseEnabled)
				{
					FlowCoordinator.CheckCombatReviewPause(cs);
				}
				bool flag2 = false;
				for (int j = 0; j < cs.Players.Count; j++)
				{
					Player player = cs.Players[j];
					if (player != null && player.Creature != null && player.Creature.IsAlive && player.Creature.CurrentHp > 0 && player.PlayerCombatState != null && player.PlayerCombatState.Hand != null && player.PlayerCombatState.Hand.Cards != null && player.PlayerCombatState.Hand.Cards.Count > 0)
					{
						flag2 = true;
						break;
					}
				}
				string phaseStatus = (_lastTreePhaseStatus = (FlowCoordinator.IsCombatReviewFrozen ? "等待审阅放行" : (isPlayPhase ? (flag2 ? "出牌中" : "抽牌准备中") : "结算/敌人回合")));
				for (int j = 0; j < cs.Players.Count; j++)
				{
					Player player = cs.Players[j];
					if (player != null)
					{
						string key = (((cs.Players.Count >= 2 && j == 0) || player.NetId == 1) ? "P1" : "P2");
						if (isPlayPhase)
						{
							NativeTacticalRlEngine.PreviewLiveSnapshot(cs, player);
						}
						SearchTreeDebugSnapshot value = null;
						SearchTreeDebugSnapshot value2 = null;
						if (NativeTacticalRlEngine.LatestSnapshotByPlayer.TryGetValue(key, out value) && value != null && object.ReferenceEquals(value.CombatRef, cs))
						{
							NativeTacticalRlEngine.SyncSnapshotLiveMetrics(value, cs, player, phaseStatus);
						}
						if (NativeTacticalRlEngine.LastNonEmptySnapshotByPlayer.TryGetValue(key, out value2) && value2 != null && !object.ReferenceEquals(value2, value) && object.ReferenceEquals(value2.CombatRef, cs))
						{
							NativeTacticalRlEngine.SyncSnapshotLiveMetrics(value2, cs, player, phaseStatus);
						}
					}
				}
			}
			catch
			{
			}
		}

		private static void TryComputeLiveTreeSnapshots()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				if (instance == null || !instance.IsInProgress || instance.IsOverOrEnding)
				{
					if (_lastObservedTreeCombatRef != null || NativeTacticalRlEngine.LatestSnapshot != null || NativeTacticalRlEngine.LatestSnapshotByPlayer.Count > 0)
					{
						_lastObservedTreeCombatRef = null;
						_lastTreePhaseStatus = "";
						NativeTacticalRlEngine.ResetForNewBattle();
						FlowCoordinator.ResetCombatReviewState();
					}
				}
				else
				{
					CombatState cs = instance.DebugOnlyGetState();
					bool flag = false;
					flag = RunManager.Instance == null || RunManager.Instance.ActionQueueSynchronizer == null || RunManager.Instance.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase;
					TryComputeLiveTreeSnapshotsForState(cs, flag);
				}
			}
			catch
			{
			}
		}

		private static void AppendSnapshotBlock(StringBuilder sb, SearchTreeDebugSnapshot snap)
		{
			if (snap == null)
			{
				return;
			}
			int num = (NativeTacticalRlEngine.ExecutedStepsThisTurnByPlayer.ContainsKey(snap.ActorTag) ? NativeTacticalRlEngine.ExecutedStepsThisTurnByPlayer[snap.ActorTag] : 0);
			int num2 = 0;
			if (snap.TopLines.Count > 0 && !string.IsNullOrEmpty(snap.TopLines[0].StepsText))
			{
				string stepsText = snap.TopLines[0].StepsText;
				num2 = ((stepsText.IndexOf("  ", StringComparison.Ordinal) >= 0) ? stepsText.Split(new string[1] { "  " }, StringSplitOptions.RemoveEmptyEntries).Length : ((stepsText.IndexOf(" -> ", StringComparison.Ordinal) < 0) ? 1 : stepsText.Split(new string[1] { " -> " }, StringSplitOptions.RemoveEmptyEntries).Length));
			}
			int num3 = Math.Max(0, num - snap.ExecutedStepsAtCapture);
			if (num2 > 0)
			{
				num3 = Math.Min(num3, num2);
			}
			string text = ((!string.IsNullOrEmpty(snap.CharacterTitle)) ? snap.CharacterTitle : ((!string.IsNullOrEmpty(snap.CharacterId)) ? snap.CharacterId : "?"));
			string text2 = "";
			if (snap.Stars > 0)
			{
				text2 = text2 + " | 星:" + snap.Stars;
			}
			if (snap.OstyAlive)
			{
				object obj = text2;
				text2 = string.Concat(obj, " | 奥斯提:", snap.OstyHp, "HP");
			}
			if (snap.TotalEnemyDoom > 0)
			{
				text2 = text2 + " | 灾厄:" + snap.TotalEnemyDoom;
			}
			string text3 = ((!string.IsNullOrEmpty(snap.PhaseStatus)) ? (" [" + snap.PhaseStatus + "]") : "");
			string text4 = (((snap.IsDead || snap.IsEndedOrDead) && !string.IsNullOrEmpty(snap.StatusNote)) ? (" " + snap.StatusNote) : "");
			int num4 = ((snap.TotalRoutesFound > 0) ? snap.TotalRoutesFound : snap.TopLines.Count);
			sb.AppendFormat("=== {0} [{1}] R{2}{3} | 当前手牌余费:{4}/{5}{6}{7} | 搜出 {8} 条路线 ({9} 节点, {10}ms) | 进度:{11}/{12} ===\n", snap.ActorTag, text, snap.RoundNumber, text3, snap.RemainingEnergy, snap.Energy, text2, text4, num4, snap.NodesEvaluated, snap.ElapsedMs, num3, num2);
			if (!string.IsNullOrEmpty(snap.ActorPowersSummaryText))
			{
				sb.AppendFormat("我方状态: {0}\n", snap.ActorPowersSummaryText);
			}
			if (!string.IsNullOrEmpty(snap.EnemySummaryText))
			{
				sb.AppendFormat("敌方: {0}\n", snap.EnemySummaryText);
			}
			if (!string.IsNullOrEmpty(snap.EnemyPowersExplainText))
			{
				sb.AppendFormat("敌方能力: {0}\n", snap.EnemyPowersExplainText);
			}
			if (snap.IsDead)
			{
				sb.AppendFormat("  {0}\n", string.IsNullOrEmpty(snap.StatusNote) ? "[已阵亡]" : snap.StatusNote);
				return;
			}
			if (snap.TopLines.Count == 0)
			{
				if (!string.IsNullOrEmpty(snap.StatusNote))
				{
					sb.AppendFormat("  {0}\n", snap.StatusNote);
				}
				else if (!string.IsNullOrEmpty(snap.PhaseStatus) && snap.PhaseStatus.IndexOf("抽牌", StringComparison.Ordinal) >= 0)
				{
					sb.AppendFormat("  ({0})\n", snap.PhaseStatus);
				}
				else
				{
					sb.Append("  (无合法可出牌 -> 结束回合)\n");
				}
				return;
			}
			for (int i = 0; i < snap.TopLines.Count; i++)
			{
				SearchTreeCandidateLine searchTreeCandidateLine = snap.TopLines[i];
				string text5 = ((searchTreeCandidateLine.Rank == 1) ? "[推荐 · " : "[");
				sb.AppendFormat("方案 #{0} {1}评 {2:F1} | 耗{3}费·剩{4}费 | 伤{5:F0} 杀{6} 甲{7}(+{8}) 预损{9:F0} 下轮{10:F1}]\n  {11}\n", searchTreeCandidateLine.Rank, text5, searchTreeCandidateLine.TerminalScore, searchTreeCandidateLine.EnergySpent, searchTreeCandidateLine.RemainingEnergyAfter, searchTreeCandidateLine.SimDamage, searchTreeCandidateLine.KillCount, searchTreeCandidateLine.FinalBlock, searchTreeCandidateLine.BlockedDamage, searchTreeCandidateLine.ExpectedDamageTaken, searchTreeCandidateLine.NextTurnInvest, searchTreeCandidateLine.StepsText);
			}
		}

		private static int EstimateWrappedLineCount(string text, float maxLinePx)
		{
			if (string.IsNullOrEmpty(text))
			{
				return 1;
			}
			int num = 0;
			float num2 = 0f;
			float num3 = ((maxLinePx > 100f) ? maxLinePx : 600f);
			foreach (char c in text)
			{
				if (c == '\n')
				{
					num++;
					num2 = 0f;
					continue;
				}
				float num4 = ((c >= '⺀') ? 15.5f : 8.5f);
				if (num2 + num4 > num3)
				{
					num++;
					num2 = num4;
				}
				else
				{
					num2 += num4;
				}
			}
			if (num2 > 0f || num == 0)
			{
				num++;
			}
			return Math.Max(1, num);
		}

		private void RefreshSearchTreeUi(bool runLiveCompute = true)
		{
			if (_treePanel == null || _treeBodyLabel == null || !FlowCoordinator.ShowSearchTreeUi)
			{
				return;
			}
			if (runLiveCompute)
			{
				TryComputeLiveTreeSnapshots();
			}
			string text = (FlowCoordinator.IsCombatReviewFrozen ? ((FlowCoordinator.CurrentReviewMode == FlowCoordinator.CombatReviewMode.EveryRound) ? "搜索树透视 [逐回合审阅已暂停 - 未放行]" : "搜索树透视 [已暂停等待审阅 - 未放行]") : (string.IsNullOrEmpty(_lastTreePhaseStatus) ? "搜索树透视 [F6]" : ("搜索树透视 [F6] (" + _lastTreePhaseStatus + ")")));
			if (_treeHeaderLabel != null && !string.Equals(_lastRenderedHeaderText, text, StringComparison.Ordinal))
			{
				_lastRenderedHeaderText = text;
				_treeHeaderLabel.Text = text;
			}
			bool isCombatReviewFrozen = FlowCoordinator.IsCombatReviewFrozen;
			string text2 = ((FlowCoordinator.CurrentReviewMode == FlowCoordinator.CombatReviewMode.EveryRound) ? "放行本回合(F8)" : "放行本场(F8)");
			if (_treeApproveBtn != null)
			{
				if (_lastApproveVisible != isCombatReviewFrozen)
				{
					_lastApproveVisible = isCombatReviewFrozen;
					_treeApproveBtn.Visible = isCombatReviewFrozen;
				}
				if (!string.Equals(_lastApproveText, text2, StringComparison.Ordinal))
				{
					_lastApproveText = text2;
					_treeApproveBtn.Text = text2;
				}
			}
			bool flag = FlowCoordinator.IsCombatReviewFrozen && FlowCoordinator.CurrentReviewMode == FlowCoordinator.CombatReviewMode.EveryRound;
			if (_treeApproveAllBtn != null && _lastApproveAllVisible != flag)
			{
				_lastApproveAllVisible = flag;
				_treeApproveAllBtn.Visible = flag;
			}
			StringBuilder stringBuilder = new StringBuilder();
			string text3;
			if (_treeSelectedActor == "DUO")
			{
				SearchTreeDebugSnapshot isolatedActorSnapshot = GetIsolatedActorSnapshot("P1");
				SearchTreeDebugSnapshot isolatedActorSnapshot2 = GetIsolatedActorSnapshot("P2");
				if (isolatedActorSnapshot == null && isolatedActorSnapshot2 == null)
				{
					text3 = "等待战斗搜索树推演快照...";
				}
				else
				{
					if (isolatedActorSnapshot != null)
					{
						AppendSnapshotBlock(stringBuilder, isolatedActorSnapshot);
					}
					else
					{
						stringBuilder.Append("=== P1 [暂无当前回合快照] ===\n");
					}
					stringBuilder.Append("----------------------------------------\n");
					if (isolatedActorSnapshot2 != null)
					{
						AppendSnapshotBlock(stringBuilder, isolatedActorSnapshot2);
					}
					else
					{
						stringBuilder.Append("=== P2 [暂无当前回合快照] ===\n");
					}
					text3 = stringBuilder.ToString().TrimEnd();
				}
			}
			else
			{
				string text4 = ((_treeSelectedActor == "AUTO") ? ResolveAutoActorTag() : _treeSelectedActor);
				SearchTreeDebugSnapshot isolatedActorSnapshot3 = GetIsolatedActorSnapshot(text4);
				if (isolatedActorSnapshot3 == null)
				{
					text3 = string.Format("等待 {0} 战斗搜索树推演快照...", text4);
				}
				else
				{
					AppendSnapshotBlock(stringBuilder, isolatedActorSnapshot3);
					text3 = stringBuilder.ToString().TrimEnd();
				}
			}
			if (!string.Equals(_lastRenderedBodyText, text3, StringComparison.Ordinal))
			{
				_lastRenderedBodyText = text3;
				_treeBodyLabel.Text = text3;
				if (_treeScroll != null && !_treeCollapsed)
				{
					int num = EstimateWrappedLineCount(text3, 600f);
					float num2 = Math.Min(540f, Math.Max(140f, (float)num * 24f + 22f));
					if (Math.Abs(_treeScroll.CustomMinimumSize.Y - num2) > 1f)
					{
						_treeScroll.CustomMinimumSize = new Vector2(630f, num2);
					}
				}
			}
			_treeUiDirty = false;
			_lastRenderedSnapshotVersion = NativeTacticalRlEngine.SnapshotVersion;
		}

		private static double _lastLiveUiSyncAtSec = -1.0;
		private const double LiveUiSyncIntervalSec = 0.15;

		private static void SyncLiveUiState(double slNowSec)
		{
			if (_instance == null || !GodotObject.IsInstanceValid(_instance)) return;
			if (_lastLiveUiSyncAtSec >= 0.0 && slNowSec >= _lastLiveUiSyncAtSec && (slNowSec - _lastLiveUiSyncAtSec) < LiveUiSyncIntervalSec)
			{
				return;
			}
			_lastLiveUiSyncAtSec = slNowSec;
			bool waitingNow = HumanFirstTurnGate.IsWaitingForP1;
			string noticeNow = ModCompatModalAndVoteGuard.ManualTakeoverNoticeText;
			bool slExpired = LocalRoomRestartSlController.Refresh(slNowSec);
			LocalSlState slStateNow = LocalRoomRestartSlController.State;
			bool slVisibleNow = LocalDuoHost.CanShowLocalRoomRestartUi();
			bool treasureRescueNow = LocalDuoHost.CanShowTreasureRescueUi();
			bool manualPotionVisibleNow = ManualBotPotionCommand5_330.CanShowManualPotionUi();
			bool manualPotionPendingNow = ManualBotPotionCommand5_330.HasPendingUndoThrowSequence()
				|| (!string.IsNullOrEmpty(_instance._manualPotionToastText) && slNowSec < _instance._manualPotionToastUntilSec);
			bool manualMenuContextChanged = false;
			if (_instance._manualPotionMenuOpen)
			{
				if (!manualPotionVisibleNow
					|| _instance._isCollapsed
					|| ManualBotPotionCommand5_330.HasMenuContextChanged(
						_instance._manualPotionOpenCombatGen,
						_instance._manualPotionOpenInCombat,
						_instance._manualPotionOpenRound,
						_instance._manualPotionOpenRoomRef))
				{
					manualMenuContextChanged = true;
					_instance.CollapseManualPotionMenu(true);
				}
			}
			bool botNamesVisibleNow = CanShowBotNamesUi();
			if (waitingNow != _instance._lastWaitingForP1Ui
				|| !string.Equals(noticeNow, _instance._lastModCompatNoticeUi, StringComparison.Ordinal)
				|| slExpired
				|| slStateNow != _instance._lastLocalSlStateUi
				|| slVisibleNow != _instance._lastLocalSlVisibleUi
				|| treasureRescueNow != _instance._lastTreasureRescueVisibleUi
				|| manualPotionVisibleNow != _instance._lastManualPotionVisibleUi
				|| manualPotionPendingNow != _instance._lastManualPotionPendingUi
				|| botNamesVisibleNow != _instance._lastBotNamesVisibleUi
				|| manualMenuContextChanged)
			{
				_instance._lastWaitingForP1Ui = waitingNow;
				_instance._lastModCompatNoticeUi = noticeNow;
				_instance._lastLocalSlStateUi = slStateNow;
				_instance._lastLocalSlVisibleUi = slVisibleNow;
				_instance._lastTreasureRescueVisibleUi = treasureRescueNow;
				_instance._lastManualPotionVisibleUi = manualPotionVisibleNow;
				_instance._lastManualPotionPendingUi = manualPotionPendingNow;
				_instance._lastBotNamesVisibleUi = botNamesVisibleNow;
				UpdateButtons();
			}
		}

		public static void TickLiveUiSync()
		{
			try
			{
				if (HeadlessClimbRuntime.IsHeadlessActive) return;
				double slNowSec = LocalRoomRestartSlController.NowSeconds();
				if (_instance == null || !GodotObject.IsInstanceValid(_instance) || !_instance.IsInsideTree())
				{
					if ((slNowSec - _lastEnsureInitAttemptSec) >= 0.5)
					{
						_lastEnsureInitAttemptSec = slNowSec;
						EnsureInitialized();
					}
					if (_instance == null || !GodotObject.IsInstanceValid(_instance)) return;
				}
				SyncLiveUiState(slNowSec);
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][UI] TickLiveUiSync error: " + ex.Message);
			}
		}

		private double _uiStatePollAccumSec = 0.25;

		public override void _Process(double delta)
		{
			base.Visible = true;
			if (ShouldPollKeyboardHotkeys(BattleTraceRecorder.IsMobilePlatform()))
			{
				EnsureHotkeyStringNames();
				if (IsSearchTreeDebugEnabled() && Input.IsActionJustPressed(_hotkeySearchTreeName))
				{
					ToggleSearchTreeUi("hotkey-F6");
				}
				if (Input.IsActionJustPressed(_hotkeyHoldKillName))
				{
					ToggleHoldKill("hotkey-F9");
				}
				if (Input.IsActionJustPressed(_hotkeyCoopSyncName))
				{
					ToggleCoopWaitForHumanFirst("hotkey-F10");
				}
				if (Input.IsActionJustPressed(_hotkeyReleaseAiTurnName))
				{
					ReleaseHumanFirstAiTurn("hotkey-F7");
				}
				if (Input.IsActionJustPressed(_hotkeyBugReportName))
				{
					TriggerBugReportExport("hotkey-F11");
				}
			}
			if (_bugReportToastRemainingSec > 0.0)
			{
				_bugReportToastRemainingSec -= delta;
				if (_bugReportToastRemainingSec <= 0.0 && _btnExportBugReport != null)
				{
					_bugReportToastRemainingSec = 0.0;
					_btnExportBugReport.Text = "打包排障日志 [F11]";
					_btnExportBugReport.RemoveThemeColorOverride("font_color");
				}
			}
			_uiStatePollAccumSec += delta;
			if (_uiStatePollAccumSec < 0.20)
			{
				return;
			}
			_uiStatePollAccumSec = 0.0;
			RepositionPanelAnchored();
			SyncLiveUiState(LocalRoomRestartSlController.NowSeconds());
			_treeRefreshAccum += delta;
			if (_treeUiDirty || _lastRenderedSnapshotVersion != NativeTacticalRlEngine.SnapshotVersion || _treeRefreshAccum >= 0.1)
			{
				_treeRefreshAccum = 0.0;
				RefreshSearchTreeUi();
			}
		}

		public override void _UnhandledInput(InputEvent @event)
		{
			InputEventKey inputEventKey = @event as InputEventKey;
			if (inputEventKey != null && inputEventKey.Pressed && !inputEventKey.Echo)
			{
				if (inputEventKey.Keycode == Key.F6 && IsSearchTreeDebugEnabled())
				{
					ToggleSearchTreeUi("hotkey-F6");
					GetViewport().SetInputAsHandled();
				}
				else if (inputEventKey.Keycode == Key.F8 && FlowCoordinator.IsCombatReviewFrozen)
				{
					FlowCoordinator.ApproveCurrentCombatReview(null, "hotkey-F8-approve");
					RefreshSearchTreeUi();
					GetViewport().SetInputAsHandled();
				}
			}
		}
	}

	public sealed class P2HandPreviewOverlay : Control
	{
		private static P2HandPreviewOverlay _instance;

		private PanelContainer _panel;

		private VBoxContainer _column;

		private HBoxContainer _row;

		private Label _title;

		private bool _shown;

		private string _fingerprint = "";

		private DateTime _lastScan = DateTime.MinValue;

		private bool _probeLogged;

		private bool _hoverEnterLogged;

		private bool _hoverExitLogged;

		private static DateTime _lastOverlayScan = DateTime.MinValue;

		private static bool _overlayCached;

		private static readonly Color PanelBg = new Color(0.06f, 0.08f, 0.12f, 0.62f);

		public static void Initialize()
		{
			try
			{
				if (_instance == null)
				{
					SceneTree sceneTree = Engine.GetMainLoop() as SceneTree;
					if (sceneTree != null && sceneTree.Root != null)
					{
						_instance = new P2HandPreviewOverlay();
						_instance.Name = "AiTeammateP2HandPreview";
						_instance.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect, LayoutPresetMode.Minsize);
						_instance.MouseFilter = MouseFilterEnum.Ignore;
						_instance.ZIndex = 1400;
						_instance.Visible = true;
						sceneTree.Root.CallDeferred("add_child", _instance);
						_instance._panel = new PanelContainer();
						_instance._panel.Name = "P2HandPreviewPanel";
						_instance._panel.MouseFilter = MouseFilterEnum.Ignore;
						_instance._panel.Modulate = new Color(1f, 1f, 1f, 0.82f);
						_instance._panel.Visible = false;
						StyleBoxFlat styleBoxFlat = new StyleBoxFlat();
						styleBoxFlat.BgColor = PanelBg;
						styleBoxFlat.SetCornerRadiusAll(8);
						styleBoxFlat.SetBorderWidthAll(1);
						styleBoxFlat.BorderColor = new Color(0.55f, 0.62f, 0.75f, 0.55f);
						styleBoxFlat.SetContentMarginAll(10f);
						_instance._panel.AddThemeStyleboxOverride("panel", styleBoxFlat);
						_instance.AddChild(_instance._panel, false, InternalMode.Disabled);
						_instance._column = new VBoxContainer();
						_instance._column.MouseFilter = MouseFilterEnum.Ignore;
						_instance._column.AddThemeConstantOverride("separation", 8);
						_instance._panel.AddChild(_instance._column, false, InternalMode.Disabled);
						_instance._title = new Label();
						_instance._title.MouseFilter = MouseFilterEnum.Ignore;
						_instance._title.AddThemeColorOverride("font_color", new Color(1f, 1f, 1f, 0.92f));
						_instance._title.AddThemeFontSizeOverride("font_size", 14);
						_instance._column.AddChild(_instance._title, false, InternalMode.Disabled);
						_instance._row = new HBoxContainer();
						_instance._row.MouseFilter = MouseFilterEnum.Ignore;
						_instance._row.AddThemeConstantOverride("separation", 10);
						_instance._column.AddChild(_instance._row, false, InternalMode.Disabled);
						GD.Print("[AiTeammate][Coord] p2-hand-preview-created node=Control mouse-filter=Ignore hover=character-rect");
						GD.Print("[AiTeammate][Coord] p2-hand-preview-ready node=PanelContainer hover=P2-creature-or-left-band");
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] p2-hand-preview-init-failed: " + ex.Message);
			}
		}

		private static FieldInfo _cachedOverlayStackField;
		private static bool _overlayStackFieldInit = false;
		private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, MemberInfo> _memberReflectionCache =
			new System.Collections.Concurrent.ConcurrentDictionary<string, MemberInfo>(StringComparer.Ordinal);
		private DateTime _lastHoverCheckUtc = DateTime.MinValue;
		private bool _lastHoverResult = false;

		public static bool ShouldSkipOverlayOnCurrentPlatform()
		{
			return FlowCoordinator.IsMobilePlatform();
		}

		public override void _Process(double delta)
		{
			try
			{
				if (ShouldSkipOverlayOnCurrentPlatform())
				{
					if (_shown)
					{
						HidePreview("mobile-disabled");
					}
					return;
				}
				if (_panel == null)
				{
					return;
				}
				if (!TurnCoordinator.IsInCombat())
				{
					if (_shown)
					{
						HidePreview("combat-end");
					}
					return;
				}
				bool flag = CanShow();
				if (flag && IsMouseOverP2CharacterThrottled())
				{
					if (!_shown)
					{
						ShowPreview("hover-enter");
					}
					else
					{
						Refresh(false);
					}
				}
				else if (_shown)
				{
					HidePreview(flag ? "hover-exit" : "choice-overlay");
				}
			}
			catch
			{
			}
		}

		private void ShowPreview(string reason)
		{
			_shown = true;
			_fingerprint = "";
			_panel.Visible = true;
			if (!_hoverEnterLogged)
			{
				_hoverEnterLogged = true;
				GD.Print("[AiTeammate][Coord] p2-hand-preview-hover-enter-detected owner=P2");
			}
			Refresh(true);
			GD.Print("[AiTeammate][Coord] p2-hand-preview shown owner=P2 count=" + CurrentCount() + " reason=" + reason);
			GD.Print("[AiTeammate][Coord] p2-hand-preview-visible owner=P2");
		}

		private void HidePreview(string reason)
		{
			if (_shown)
			{
				_shown = false;
				_panel.Visible = false;
				_fingerprint = "";
				if (!_hoverExitLogged)
				{
					_hoverExitLogged = true;
					GD.Print("[AiTeammate][Coord] p2-hand-preview-hover-exit-detected owner=P2");
				}
				GD.Print("[AiTeammate][Coord] p2-hand-preview hidden owner=P2 reason=" + reason);
				GD.Print("[AiTeammate][Coord] p2-hand-preview-hidden owner=P2");
			}
		}

		private bool CanShow()
		{
			if (!TurnCoordinator.IsInCombat())
			{
				return false;
			}
			if (FlowCoordinator.GetPlayer2() == null)
			{
				return false;
			}
			if (HasBlockingChoiceOverlay())
			{
				return false;
			}
			return true;
		}

		private static bool HasBlockingChoiceOverlay()
		{
			try
			{
				DateTime utcNow = DateTime.UtcNow;
				if ((utcNow - _lastOverlayScan).TotalMilliseconds < 250.0)
				{
					return _overlayCached;
				}
				_lastOverlayScan = utcNow;
				bool flag = false;
				try
				{
					if (FlowCoordinator.IsSubPageManualInteracting)
					{
						flag = true;
					}
				}
				catch
				{
				}
				if (!flag)
				{
					flag = ScanOverlayStack();
				}
				_overlayCached = flag;
				return flag;
			}
			catch
			{
				return false;
			}
		}

		private static bool ScanOverlayStack()
		{
			try
			{
				NOverlayStack instance = NOverlayStack.Instance;
				if (instance == null)
				{
					return false;
				}
				if (!_overlayStackFieldInit)
				{
					_cachedOverlayStackField = AccessTools.Field(typeof(NOverlayStack), "_overlays");
					_overlayStackFieldInit = true;
				}
				IList list = ((_cachedOverlayStackField != null) ? (_cachedOverlayStackField.GetValue(instance) as IList) : null);
				if (list == null)
				{
					return false;
				}
				foreach (object item in list)
				{
					Node node = item as Node;
					if (node != null && GodotObject.IsInstanceValid(node))
					{
						string name = node.GetType().Name;
						if (name.IndexOf("CardRewardSelection", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							return true;
						}
						if (name.IndexOf("CardGrid", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							return true;
						}
						if (name.IndexOf("ChooseACard", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							return true;
						}
						if (name.IndexOf("DeckUpgradeSelect", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							return true;
						}
						if (name.IndexOf("RewardsScreen", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							return true;
						}
					}
				}
			}
			catch
			{
			}
			return false;
		}

		private int CurrentCount()
		{
			Player player = FlowCoordinator.GetPlayer2();
			CardPile cardPile = ((player != null) ? PileType.Hand.GetPile(player) : null);
			return (cardPile != null && cardPile.Cards != null) ? cardPile.Cards.Count : 0;
		}

		private string CurrentFingerprint(Player p2)
		{
			CardPile cardPile = ((p2 != null) ? PileType.Hand.GetPile(p2) : null);
			if (cardPile == null || cardPile.Cards == null)
			{
				return "empty";
			}
			return string.Join("|", cardPile.Cards.Where((CardModel c) => c != null).Select(delegate(CardModel c)
			{
				string text = ((c.Id != null) ? c.Id.ToString() : "unknown");
				string text2 = "";
				try
				{
					text2 = (c.IsUpgraded ? ":U" : "");
				}
				catch
				{
				}
				return text + text2;
			}).ToArray());
		}

		private string HeaderText(Player p2)
		{
			int num = CurrentCount();
			int num2 = 0;
			int num3 = 0;
			try
			{
				if (p2 != null && p2.PlayerCombatState != null)
				{
					num2 = p2.PlayerCombatState.Energy;
					num3 = p2.PlayerCombatState.Stars;
				}
			}
			catch
			{
			}
			string text = "P2 手牌 (" + num + "张) | 能量: " + num2;
			if (num3 > 0)
			{
				text = text + " | 星: " + num3;
			}
			return text;
		}

		private void Refresh(bool force)
		{
			if (!_shown || _panel == null || _row == null || _title == null)
			{
				return;
			}
			DateTime utcNow = DateTime.UtcNow;
			if (!force && (utcNow - _lastScan).TotalMilliseconds < 200.0)
			{
				return;
			}
			_lastScan = utcNow;
			Player player = FlowCoordinator.GetPlayer2();
			string text = CurrentFingerprint(player) + "#" + HeaderText(player) + "#" + (int)AiTeammateUiToggleOverlay.SafeGetViewportSize(this).X;
			if (!force && text == _fingerprint)
			{
				return;
			}
			_fingerprint = text;
			Node[] array = _row.GetChildren().ToArray();
			foreach (Node node in array)
			{
				_row.RemoveChild(node);
				node.QueueFree();
			}
			_title.Text = HeaderText(player);
			int num = 0;
			CardPile cardPile = ((player != null) ? PileType.Hand.GetPile(player) : null);
			if (cardPile != null && cardPile.Cards != null)
			{
				foreach (CardModel card in cardPile.Cards)
				{
					if (card != null)
					{
						num++;
						_row.AddChild(BuildCardWidget(card), false, InternalMode.Disabled);
					}
				}
			}
			if (num == 0)
			{
				Label label = new Label();
				label.Text = "（手牌为空）";
				label.MouseFilter = MouseFilterEnum.Ignore;
				label.AddThemeColorOverride("font_color", new Color(1f, 1f, 1f, 0.6f));
				_row.AddChild(label, false, InternalMode.Disabled);
			}
			PositionPanel(num);
		}

		private void PositionPanel(int count)
		{
			if (_panel != null)
			{
				Vector2 size = AiTeammateUiToggleOverlay.SafeGetViewportSize(this);
				float num = Math.Max(0.7f, Math.Min(1.2f, size.Y / 900f));
				float num2 = 150f * num;
				float num3 = 210f * num;
				int num4 = Math.Max(1, count);
				float val = Math.Min(size.X * 0.72f, (float)num4 * (num2 + 10f) + 24f);
				_panel.Position = new Vector2(Math.Max(40f, size.X * 0.08f), Math.Max(80f, size.Y * 0.14f));
				_panel.CustomMinimumSize = new Vector2(Math.Max(280f, val), num3 + 62f);
				if (!_probeLogged)
				{
					_probeLogged = true;
					GD.Print("[AiTeammate][Coord] p2-hand-preview-layout pos=" + _panel.Position.X.ToString("F0") + "," + _panel.Position.Y.ToString("F0") + " size=" + _panel.CustomMinimumSize.X.ToString("F0") + "," + _panel.CustomMinimumSize.Y.ToString("F0"));
				}
			}
		}

		private Control BuildCardWidget(CardModel card)
		{
			float num = Math.Max(0.7f, Math.Min(1.2f, AiTeammateUiToggleOverlay.SafeGetViewportSize(this).Y / 900f));
			PanelContainer panelContainer = new PanelContainer();
			panelContainer.MouseFilter = MouseFilterEnum.Ignore;
			panelContainer.CustomMinimumSize = new Vector2(150f * num, 210f * num);
			panelContainer.Modulate = new Color(1f, 1f, 1f, 0.85f);
			StyleBoxFlat styleBoxFlat = new StyleBoxFlat();
			styleBoxFlat.BgColor = new Color(0.1f, 0.12f, 0.17f, 0.78f);
			styleBoxFlat.BorderColor = RarityBorder(card);
			styleBoxFlat.SetBorderWidthAll(2);
			styleBoxFlat.SetCornerRadiusAll(6);
			styleBoxFlat.SetContentMarginAll(6f);
			panelContainer.AddThemeStyleboxOverride("panel", styleBoxFlat);
			VBoxContainer vBoxContainer = new VBoxContainer();
			vBoxContainer.MouseFilter = MouseFilterEnum.Ignore;
			vBoxContainer.AddThemeConstantOverride("separation", 4);
			panelContainer.AddChild(vBoxContainer, false, InternalMode.Disabled);
			HBoxContainer hBoxContainer = new HBoxContainer();
			hBoxContainer.MouseFilter = MouseFilterEnum.Ignore;
			hBoxContainer.AddThemeConstantOverride("separation", 6);
			vBoxContainer.AddChild(hBoxContainer, false, InternalMode.Disabled);
			Label label = new Label();
			label.Text = CostText(card);
			label.MouseFilter = MouseFilterEnum.Ignore;
			label.AddThemeFontSizeOverride("font_size", 15);
			label.AddThemeColorOverride("font_color", new Color(0.85f, 0.93f, 1f, 0.95f));
			hBoxContainer.AddChild(label, false, InternalMode.Disabled);
			Label label2 = new Label();
			string text = "?";
			try
			{
				text = card.Title;
			}
			catch
			{
			}
			if (string.IsNullOrEmpty(text))
			{
				try
				{
					text = card.Id.ToString();
				}
				catch
				{
					text = "?";
				}
			}
			bool flag = false;
			try
			{
				flag = card.IsUpgraded;
			}
			catch
			{
			}
			label2.Text = (flag ? (text + "+") : text);
			label2.AutowrapMode = TextServer.AutowrapMode.WordSmart;
			label2.SizeFlagsHorizontal = SizeFlags.ExpandFill;
			label2.MouseFilter = MouseFilterEnum.Ignore;
			label2.AddThemeFontSizeOverride("font_size", 12);
			label2.AddThemeColorOverride("font_color", flag ? new Color(0.55f, 0.95f, 0.55f, 0.95f) : new Color(1f, 1f, 1f, 0.95f));
			hBoxContainer.AddChild(label2, false, InternalMode.Disabled);
			Label label3 = new Label();
			label3.Text = TypeText(card);
			label3.MouseFilter = MouseFilterEnum.Ignore;
			label3.AddThemeFontSizeOverride("font_size", 10);
			label3.AddThemeColorOverride("font_color", new Color(0.75f, 0.8f, 0.88f, 0.85f));
			vBoxContainer.AddChild(label3, false, InternalMode.Disabled);
			Label label4 = new Label();
			label4.Text = StripBbcode(DescriptionText(card));
			label4.AutowrapMode = TextServer.AutowrapMode.WordSmart;
			label4.SizeFlagsVertical = SizeFlags.ExpandFill;
			label4.MouseFilter = MouseFilterEnum.Ignore;
			label4.AddThemeFontSizeOverride("font_size", 10);
			label4.AddThemeColorOverride("font_color", new Color(0.9f, 0.92f, 0.96f, 0.9f));
			vBoxContainer.AddChild(label4, false, InternalMode.Disabled);
			return panelContainer;
		}

		private static string CostText(CardModel card)
		{
			try
			{
				object obj = Member(card, "HasEnergyCostX");
				if (obj is bool && (bool)obj)
				{
					return "X";
				}
				int num = 0;
				bool flag = false;
				try
				{
					num = card.EnergyCost.GetResolved();
					flag = true;
				}
				catch
				{
				}
				if (!flag)
				{
					object obj3 = Member(card, "CanonicalEnergyCost");
					if (obj3 != null)
					{
						try
						{
							num = Convert.ToInt32(obj3);
						}
						catch
						{
						}
					}
				}
				string text = num.ToString();
				object obj5 = Member(card, "CurrentStarCost");
				if (obj5 != null)
				{
					try
					{
						int num2 = Convert.ToInt32(obj5);
						if (num2 > 0)
						{
							text = text + "*" + num2;
						}
					}
					catch
					{
					}
				}
				return text;
			}
			catch
			{
				return "?";
			}
		}

		private static string TypeText(CardModel card)
		{
			try
			{
				string text = card.Type.ToString();
				if (text.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return "攻击";
				}
				if (text.IndexOf("Skill", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return "技能";
				}
				if (text.IndexOf("Power", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return "能力";
				}
				if (text.IndexOf("Status", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return "状态";
				}
				if (text.IndexOf("Curse", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return "诅咒";
				}
				return text;
			}
			catch
			{
				return "卡牌";
			}
		}

		private static Color RarityBorder(CardModel card)
		{
			try
			{
				string text = card.Rarity.ToString();
				if (text.IndexOf("Rare", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return new Color(0.95f, 0.78f, 0.25f, 0.9f);
				}
				if (text.IndexOf("Uncommon", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return new Color(0.42f, 0.72f, 0.95f, 0.9f);
				}
				if (text.IndexOf("Special", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return new Color(0.72f, 0.55f, 0.95f, 0.9f);
				}
			}
			catch
			{
			}
			return new Color(0.62f, 0.66f, 0.72f, 0.85f);
		}

		private static string DescriptionText(CardModel card)
		{
			try
			{
				return card.GetDescriptionForPile(PileType.Hand) ?? "";
			}
			catch
			{
			}
			try
			{
				return (card.Description != null) ? card.Description.GetFormattedText() : "";
			}
			catch
			{
			}
			return "";
		}

		private static string StripBbcode(string text)
		{
			if (string.IsNullOrEmpty(text))
			{
				return "";
			}
			StringBuilder stringBuilder = new StringBuilder(text.Length);
			bool flag = false;
			foreach (char c in text)
			{
				switch (c)
				{
				case '[':
					flag = true;
					continue;
				case ']':
					if (flag)
					{
						flag = false;
						continue;
					}
					break;
				}
				if (!flag)
				{
					stringBuilder.Append(c);
				}
			}
			return stringBuilder.ToString();
		}

		private static object Member(object obj, string name)
		{
			if (obj == null || string.IsNullOrEmpty(name))
			{
				return null;
			}
			try
			{
				Type type = obj.GetType();
				string cacheKey = (type.FullName ?? type.Name) + "|" + name;
				MemberInfo cached;
				if (!_memberReflectionCache.TryGetValue(cacheKey, out cached))
				{
					cached = (MemberInfo)type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
						?? (MemberInfo)type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					_memberReflectionCache[cacheKey] = cached;
				}
				PropertyInfo property = cached as PropertyInfo;
				if (property != null)
				{
					try
					{
						return property.GetValue(obj, null);
					}
					catch
					{
					}
				}
				FieldInfo field = cached as FieldInfo;
				if (field != null)
				{
					try
					{
						return field.GetValue(obj);
					}
					catch
					{
					}
				}
			}
			catch
			{
			}
			return null;
		}

		private bool IsMouseOverP2CharacterThrottled()
		{
			DateTime utcNow = DateTime.UtcNow;
			if ((utcNow - _lastHoverCheckUtc).TotalMilliseconds < 100.0)
			{
				return _lastHoverResult;
			}
			_lastHoverCheckUtc = utcNow;
			_lastHoverResult = IsMouseOverP2Character();
			return _lastHoverResult;
		}

		private bool IsMouseOverP2Character()
		{
			try
			{
				Player player = FlowCoordinator.GetPlayer2();
				if (player == null)
				{
					return false;
				}
				Vector2 mousePosition = GetViewport().GetMousePosition();
				return GetP2CharacterRect(player).HasPoint(mousePosition);
			}
			catch
			{
				return false;
			}
		}

		private Rect2 GetP2CharacterRect(Player p2)
		{
			Vector2 size = AiTeammateUiToggleOverlay.SafeGetViewportSize(this);
			float num = Math.Max(0.65f, Math.Min(1.35f, size.Y / 900f));
			Rect2 result = new Rect2(new Vector2(Math.Max(8f, size.X * 0.012f), size.Y * 0.25f), new Vector2(Math.Min(size.X * 0.28f, 380f * num), Math.Min(size.Y * 0.42f, 360f * num)));
			Rect2 rect;
			if (!TryGetCreatureRect(p2, out rect))
			{
				return result;
			}
			float num2 = Math.Min(result.Position.X, rect.Position.X);
			float num3 = Math.Min(result.Position.Y, rect.Position.Y);
			float num4 = Math.Max(result.Position.X + result.Size.X, rect.Position.X + rect.Size.X);
			float num5 = Math.Max(result.Position.Y + result.Size.Y, rect.Position.Y + rect.Size.Y);
			return new Rect2(new Vector2(num2, num3), new Vector2(Math.Max(1f, num4 - num2), Math.Max(1f, num5 - num3)));
		}

		private static bool TryGetCreatureRect(Player p2, out Rect2 rect)
		{
			rect = default(Rect2);
			try
			{
				object instance = NCombatRoom.Instance;
				if (instance == null || p2 == null || p2.Creature == null)
				{
					return false;
				}
				IEnumerable enumerable = Member(instance, "CreatureNodes") as IEnumerable;
				if (enumerable == null)
				{
					return false;
				}
				foreach (object item in enumerable)
				{
					Control control = item as Control;
					if (control == null || !GodotObject.IsInstanceValid(control))
					{
						continue;
					}
					object obj = Member(item, "Creature") ?? Member(item, "Model");
					if (obj == null || !object.ReferenceEquals(obj, p2.Creature))
					{
						continue;
					}
					Control control2 = Member(item, "Hitbox") as Control;
					if (control2 != null && GodotObject.IsInstanceValid(control2))
					{
						Vector2 globalPosition = control2.GlobalPosition;
						Vector2 size = control2.Size;
						if (size.X > 4f && size.Y > 4f)
						{
							rect = new Rect2(globalPosition, size);
							return true;
						}
					}
					Vector2 globalPosition2 = control.GlobalPosition;
					Vector2 size2 = control.Size;
					if (size2.X > 4f && size2.Y > 4f)
					{
						rect = new Rect2(globalPosition2, size2);
						return true;
					}
					return false;
				}
			}
			catch
			{
			}
			return false;
		}
	}

}
