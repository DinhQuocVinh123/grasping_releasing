using UnityEngine;

/// <summary>
/// Builds the virtual glove hand FROM THE CAMERA IMAGE (see HandImageFit): for each image result from Python, the
/// 9 points become 9 rays from the camera at capture time -> solve once -> between two images the hand only glides
/// smoothly towards the new result. When Python loses the hand, the last pose is kept for _holdSeconds, then the wrist
/// blends back to the Quest hand.
///
/// FingerUDPReceiver calls Drive() every time HandVisual has written the joints. Disabling this component gives the
/// plain Quest hand (only the middle, ring and little fingers stay curled).
///
/// Per image result: a One Euro filter (strong when the hand is still, light when it moves), then one display smoothing
/// stage per rendered frame plus extrapolation along the filtered velocity.
///
/// A bad fit (e.g. the hand turning over, the model unsure) never stops the hand: the wrist POSITION keeps following (the
/// palm rays fix where the hand is even when its rotation is wrong), only the rotation and the finger angles wait for a good
/// result. (Before 29/10 a bad fit held the whole hand still: turning the hand palm up, the real hand moved 83 cm while the
/// virtual one moved 23 cm.)
/// </summary>
public sealed class ImageHandSolver : MonoBehaviour
{
    [Tooltip("Time constant (s) of the display smoothing, from the filtered result to the rendered frame, so the hand moves evenly " +
             "between images (~15-18 images/s).")]
    [SerializeField] private float _displaySeconds = 0.025f;
    [Header("One Euro filter (per solve): hand still -> strong smoothing, hand moving -> follows quickly")]
    [Tooltip("Cutoff frequency with the hand still (Hz). Lower = smoother but more lag.")]
    [SerializeField] private float _minCutoff = 0.7f;
    [Tooltip("Extra cutoff per unit of wrist speed (Hz per m/s).")]
    [SerializeField] private float _betaPosition = 60f; // replay lab 31/10: 200 let the model's few-mm jitter open the filter
    [Tooltip("Extra cutoff per unit of wrist rotation speed (Hz per degree/s).")]
    [SerializeField] private float _betaRotation = 0.1f;
    [Tooltip("Extra cutoff per unit of finger joint speed (Hz per degree/s), per joint.")]
    [SerializeField] private float _betaAngle = 0.05f;
    [Tooltip("Cutoff used when estimating speed (Hz).")]
    [SerializeField] private float _speedCutoff = 1f;
    [Tooltip("Between two images, push the wrist forward along its velocity by this fraction (0 = wait for the next image).")]
    [SerializeField] private float _extrapolate = 1f;
    [Tooltip("Same as above, for the wrist rotation and finger angles.")]
    [SerializeField] private float _extrapolateRotation = 0.5f;
    [Tooltip("Extrapolate at most this long after the last solve (images arrive about every 0.06 s).")]
    [SerializeField] private float _maxExtrapolateSeconds = 0.06f;
    [Header("Big turns (e.g. turning the palm over)")]
    [Tooltip("The shown wrist turns at most this fast (degrees/s). Turning the palm over, the solver jumps 110-130 degrees in ONE image " +
             "(it switches between the palm-down and palm-up reading); without a limit the shown hand snapped there in 1-2 images " +
             "(glove_diag 31/10 18:21). 0 = no limit.")]
    [SerializeField] private float _maxTurnSpeed = 0f;
    [Tooltip("...and speeds up at most this fast (degrees/s per s), so a big turn starts smoothly instead of with a jerk. 0 = no limit.")]
    [SerializeField] private float _turnAccel = 12000f;
    // Replay lab 31/10 (7 recordings, 140 turns of > 90 degrees; tools/analysis/replay_lab_turns.py) with the two settings below:
    // longest stall inside a turn 139-833 -> 14-347 ms (median 0-69 -> 0-14 ms), peak shown speed 815-2922 -> 596-775 deg/s,
    // delay behind the solve 111-215 -> 83-181 ms; ordinary recordings: same fit, jitter and lag. A speed cap (_maxTurnSpeed 900)
    // smoothed a little more but added delay, so it stays off.
    [Tooltip("A big rotation change confirmed by the next image is taken at once by the per-image filter (the display above glides to " +
             "it). Off: the filter starts slowly (its speed estimate is still low) and then whips: 10 -> 21 -> 64 -> 90 -> 123 degrees.")]
    [SerializeField] private bool _commitConfirmedTurns = true;
    [Tooltip("An unconfirmed rotation jump (waiting for the next image) is already followed this much (0..1) instead of not at all, so " +
             "the hand starts turning at once; a wrong single-image flip then costs only this fraction of a wobble.")]
    [Range(0f, 1f)]
    [SerializeField] private float _unconfirmedTurnFollow = 0.4f;

    [Header("Pinch: fingertips stop at the skin")]
    [Tooltip("The thumb's and index's last two segments may not come closer than this (m, centre line to centre line, at hand " +
             "scale 1) = the two fingers' thickness on the glove mesh (GloveReplayLab.MeasureFingers 31/10: thumb tip 9.4 mm, index " +
             "tip 7.3 mm). Closer -> both fingers are opened back along the open -> pinched path until they just touch. 0 = off.")]
    [SerializeField] private float _tipSurfaceGap = 0.0165f;

    [Header("Still hand: hide the model's jitter")]
    [Tooltip("The shown wrist hangs on a 'rope' this long (m) behind the filtered result: changes smaller than this (the model's " +
             "jitter with the hand held still) do not move it, a real motion pulls it along at once. 0 = off.")]
    [SerializeField] private float _holdPosition = 0.004f;
    [Tooltip("Same for the wrist rotation (degrees).")]
    [SerializeField] private float _holdRotation = 2f;
    [Tooltip("Same for each thumb / index joint angle (degrees).")]
    [SerializeField] private float _holdAngle = 2.5f;
    // Replay lab 31/10 (3 recordings, hand still < 2.5 cm/s): wrist drift ~20 -> ~13 mm/s, fingertips ~40 -> ~30 mm/s, high-frequency
    // jitter median 0.7 -> 0.1 mm; cost: 2-5 mm more lag while moving. Larger holds: little less jitter, clearly more lag.

    [Header("Trust of each result")]
    [Tooltip("Image error (palm lengths) below this = fully trusted; above _errBad = rotation and fingers wait for a better result.")]
    [SerializeField] private float _errGood = 0.07f;
    [SerializeField] private float _errBad = 0.20f;
    [Tooltip("Wrist rotation jumping more than this (degrees) from the filtered result, NOT confirmed by the previous result -> the rotation waits.")]
    [SerializeField] private float _jumpDegrees = 15f;
    [Tooltip("Two consecutive results within this (degrees, less than 0.2 s apart) = a real motion is confirmed (e.g. a fast wrist turn).")]
    [SerializeField] private float _confirmDegrees = 10f;
    [Tooltip("...and at most this far apart (s). It was 0.2 s: when the PC slowed to 3-5 images/s (recording 29/10 15:59), no turn was ever " +
             "confirmed and the virtual hand stayed 146 degrees off for 3 s while every result agreed.")]
    [SerializeField] private float _confirmSeconds = 0.5f;
    [Tooltip("Mean confidence of the model's points, from low to high: below = not trusted, above = fully trusted.")]
    [SerializeField] private float _confLow = 0.25f;
    [SerializeField] private float _confHigh = 0.6f;
    [Tooltip("Rotation / finger results trusted below this are dropped; accepted ones are followed at least at _acceptFloor.")]
    [SerializeField] private float _rejectBelow = 0.1f;
    [Range(0.1f, 1f)]
    [SerializeField] private float _acceptFloor = 0.9f; // replay lab 29/10: 0.6 -> 0.9 cut frames > 0.2 palm lengths off 4.2% -> 3.1% (163121), same jitter
    [Tooltip("The wrist POSITION follows at least this fast even when the fit is bad (0 = it waits like the rotation).")]
    [Range(0f, 1f)]
    [SerializeField] private float _positionFloor = 0.5f;
    [Tooltip("The hand counts as SEEN while the 3 palm points (wrist, thumb base, index base) reach this confidence trust; the fit error does " +
             "not matter for it. Not seen for _holdSeconds -> the wrist goes back to the Quest hand, the force gate closes.")]
    [SerializeField] private float _seenTrust = 0.3f;

    [Header("Hand leaving the camera frame")]
    [Tooltip("ON: points in the image edge band or outside the image (the model GUESSES them) get weight 0 in the solve. " +
             "A finger with fewer than _minFingerPoints points in frame KEEPS its last good pose. The whole hand with fewer than _minInFramePoints " +
             "points (or none of the 3 palm points) -> no solve, the hand counts as not seen.")]
    [SerializeField] private bool _rejectEdgePoints = true;
    [Tooltip("Image edge band (fraction of width / height) treated as 'too close to the edge, not trusted'.")]
    [Range(0f, 0.15f)]
    [SerializeField] private float _edgeMargin = 0.03f;
    [Range(3, 9)]
    [SerializeField] private int _minInFramePoints = 5;
    [Range(1, 4)]
    [SerializeField] private int _minFingerPoints = 2;
    [Tooltip("ON: while the thumb or index pose is HELD (out of frame) -> ForceWeight goes to 0 and GloveForceEsp32Output's force gate fades " +
             "the force out (no pushing on a finger that is frozen).")]
    [SerializeField] private bool _cutForceWhenFingerFrozen = true;
    [Header("Fingers hidden behind the hand (e.g. two fingers pointing forward)")]
    [Tooltip("A finger whose points' mean confidence is below this counts as HIDDEN: its points leave the solve (wrong guesses would " +
             "twist the wrist) and it keeps its pose. 0 = off.")]
    [SerializeField] private float _hiddenFingerConfidence = 0.3f;
    [Tooltip("...or whose chain on the image is longer than this many palm lengths (wrist point to index base): clearly seen fingers stay " +
             "below ~1.0; with the fingers pointing forward the model scattered the thumb points over 2-3 (recording 31/10 15:17). 0 = off.")]
    [SerializeField] private float _hiddenFingerImageLength = 1.4f;
    [Tooltip("INDEX pointing along the camera ray: its last two segments shorter than this many palm lengths on the image (the model put " +
             "the outer points on the fingertip ring, the only part it sees). Its two middle points then leave the solve and the tip point " +
             "stays: replay lab on 31/10 15:17 (fingers pointing forward), shown hand vs the model's points on the image, median: palm " +
             "0.33 -> 0.06, index tip 0.27 -> 0.04 palm lengths. Holding the finger straight as well fitted worse (0.11 / 0.09). " +
             "Triggers on 63% of those images, under 0.2% of three ordinary recordings. 0 = off.")]
    [SerializeField] private float _pointingTipPart = 0.2f;
    [Tooltip("...not while the thumb tip (when seen) is this close to the index tip on the image (palm lengths): a pinch.")]
    [SerializeField] private float _pointingPinchGap = 0.35f;
    [Tooltip("With a finger hidden or pointing, the image is also accepted when the 3 palm points alone have at least this mean " +
             "confidence (31/10 15:17: glove in view 94% >= 0.5, no glove in view 0%).")]
    [SerializeField] private float _palmConfidenceWhenHidden = 0.5f;
    [Header("Unsure thumb (half hidden: the model guesses and its guesses jump around)")]
    [Tooltip("Thumb points with a mean confidence below this are UNSURE: they may not jump. Hand held still with the thumb half hidden " +
             "behind it (recordings 30/10 12:32, 29/10 10:32): the model's thumb points hopped between two places from one image to the " +
             "next (confidence 0.3-0.5, wrist and index points still) and the solver turned the whole hand over to follow them. 0 = off.")]
    [SerializeField] private float _unsureThumbConfidence = 0.5f;
    [Tooltip("...jump = a thumb point further than this (palm lengths, in the frame of the wrist -> index base line, so moving or " +
             "turning the hand in the image does not count) from where the thumb was last accepted. The thumb points (base included) " +
             "then leave the solve and the thumb keeps its pose, as when hidden.")]
    [SerializeField] private float _unsureThumbJump = 0.3f;
    [Tooltip("...until the unsure points have stayed in their new place this long (s): the thumb really moved there.")]
    [SerializeField] private float _unsureThumbConfirmSeconds = 0.35f;

    [Tooltip("When the solver switches to a different interpretation (e.g. the hand turned over), glide to the new pose over this time (s).")]
    [SerializeField] private float _switchSeconds = 0.2f;
    [Tooltip("Python lost the hand: keep the last pose this long (s) before the wrist goes back to the Quest hand.")]
    [SerializeField] private float _holdSeconds = 1.0f;
    [Tooltip("Blend time between the image hand and the Quest hand (s).")]
    [SerializeField] private float _blendSeconds = 0.3f;
    [Tooltip("The Quest's hand depth is averaged over this many seconds before being used as the depth hint.")]
    [SerializeField] private float _depthPriorSeconds = 0.4f;
    [Tooltip("If the previous answer is older than this (s), solve from scratch instead of starting from it.")]
    [SerializeField] private float _warmSeconds = 0.5f;
    [Tooltip("Points with a confidence below this are ignored.")]
    [SerializeField] private float _minConfidence = 0.2f;
    [Tooltip("Mean confidence of the 9 points below this = the model is not looking at the glove (bare hand, controller, desk) -> no solve, " +
             "the hand counts as not seen. Recordings 29/10: glove in view 0.70+ (10th percentile), no glove 0.30 (median), 0.42 (90th percentile).")]
    [SerializeField] private float _minMeanConfidence = 0.5f;
    [Tooltip("The wrist rotation has been waiting this long (s) for a trusted result while consecutive results agree with each other -> " +
             "follow them anyway at _staleFollow (a pose the solver cannot fit well, e.g. fingers pointing away, otherwise froze the rotation for seconds).")]
    [SerializeField] private float _maxRotationWait = 0.3f;
    [Range(0f, 1f)]
    [SerializeField] private float _staleFollow = 0.35f;
    [Tooltip("Weight of point 1 (thumb base near the wrist; no tape marker there, so the model places it less reliably).")]
    [SerializeField] private float _thumbBaseWeight = 0.5f;
    [Tooltip("Glove hand size = the size the Quest measures for the BARE LEFT HAND (Hand.Scale); the Quest's size estimate for the gloved " +
             "hand is unreliable. Until the left hand has been seen, keep the size the Quest set. The glove's own proportions: see Glove size.")]
    [SerializeField] private bool _useLeftHandScale = true;

    [Header("Glove size (the gloved hand as the model sees it is bigger than the bare-hand rig)")]
    [Tooltip("Thumb / index length relative to the rig. Measured 29/10 with both passthrough cameras (recording 16:02, 210 frames where the " +
             "model was sure of every point; each frame's points cut at the two-camera depth, 80th percentile): thumb chain 82 mm = rig, index " +
             "chain 89 mm vs 80 mm (a 14:25 recording gave x1.2). With the rig's size the solver pulled the hand ~7 cm closer to make it look big enough.")]
    [SerializeField] private float _thumbLength = 1f;
    [SerializeField] private float _indexLength = 1.12f;
    [Tooltip("The model's wrist point sits on the glove cuff, this far down the forearm from the rig's wrist joint (wrist frame, m, before the hand " +
             "scale): wrist point -> index base measured 140-147 mm vs the rig's 98 mm.")]
    [SerializeField] private float _wristPointDown = 0.0376f;
    [Tooltip("Whole gloved hand vs the bare-hand size (on top of the left hand's size): a hand too small for the image is solved too close " +
             "to the camera. 1 = bare-hand size. Replay lab 30/10 against both passthrough cameras (163121): 1 -> hand 2.5 cm too close, " +
             "3D error 3.2 cm; 1.1 -> 0.9 cm, 2.6 cm (1.15: 0.3 cm, 2.8 cm).")]
    [SerializeField] private float _gloveScale = 1.1f;

    [Header("Natural finger shape (display only)")]
    [Tooltip("ON: before the angles are written to the bones, reshape thumb and index so they look like a real finger (the solve and its " +
             "filters are untouched): the glove hides the middle joints, so the model's points there carry a bias (index middle joint " +
             "bent ~30 degrees with a stiff tip, never fully straight). OFF since 30/10: the reshaped index stuck out past the real finger in " +
             "the headset (replay lab: index tip 1.3 cm from the solve, 0.2 cm without it).")]
    [SerializeField] private bool _naturalFingerShape = false;
    [Tooltip("Index base (x) and middle (y) joint flexion (degrees) read when the real finger is straight; subtracted and the range rescaled.")]
    [SerializeField] private Vector2 _indexStraightBias = new Vector2(10f, 15f);
    [Tooltip("The index distal joint follows the middle joint within this ratio (real fingers: distal ~2/3 of middle).")]
    [SerializeField] private Vector2 _indexDistalRatio = new Vector2(0.5f, 0.8f);
    [Tooltip("Maximum sideways spread of the index finger (degrees).")]
    [SerializeField] private float _indexSpreadLimit = 10f;

    // The 3 palm points: wrist (0), thumb base (1), index base (5) -- they decide the wrist position / rotation
    private static readonly int[] PalmPoints = { 0, 1, 5 };
    private const int N = HandImageFit.Points;

    private FingerUDPReceiver _receiver;
    private GloveLiveStreamer _streamer;
    private Transform _wrist;
    private FingerChainFitter _thumb, _index;
    private HandImageFit _fit;
    private Transform[] _between;      // bones between the wrist and the finger bases (e.g. the index metacarpal)
    private Quaternion[] _betweenRest;
    private Transform[] _thumbChain = new Transform[0], _indexChain = new Transform[0]; // [root, .., distal, tip]
    private readonly float[] _tipShown = new float[8], _tipOpen = new float[8];
    private float _turnSpeed;                       // current shown turning speed (degrees/s, see _maxTurnSpeed)
    private Vector3 _holdP;                         // the 'rope' end of the shown pose (_holdPosition / _holdRotation / _holdAngle)
    private Quaternion _holdR = Quaternion.identity;
    private readonly float[] _holdA = new float[8];
    private Transform[] _restJoints = new Transform[0]; // every XRHand_* joint below the wrist, and its rest local position
    private Vector3[] _restJointPos = new Vector3[0];

    private readonly Vector2[] _uv = new Vector2[N];
    private readonly float[] _conf = new float[N];
    private readonly float[] _confIn = new float[N]; // = _conf, with points near / outside the image edge set to 0
    private readonly Vector3[] _dirs = new Vector3[N];
    private readonly float[] _w = new float[N];
    // Render check: the index angles last written to the bones, and how far the index bones really are from them just before
    // rendering (Application.onBeforeRender) -- something writing the bones after us would show here
    private readonly float[] _writtenA = new float[8];
    private bool _bonesWritten;
    private readonly Vector3[] _gapJoints = new Vector3[HandImageFit.Points];
    /// <summary>Largest distance (mm) between an index bone just before rendering and where the solver put that joint (latest frame).</summary>
    public float RenderGapMm { get; private set; }
    /// <summary>Distance (mm) between the thumb's and index's last segments before / after the pinch surface stop, and how far the
    /// fingers were opened back (0 = not at all, 1 = fully to the open pose). Written by WriteBones.</summary>
    public float TipGapRawMm { get; private set; }
    public float TipGapMm { get; private set; }
    public float TipOpenBack { get; private set; }
    /// <summary>...and what changed since WriteBones: largest index bone rotation (degrees), largest rotation of the bones between the
    /// wrist and the finger bases away from their rest pose (degrees), hand size (ratio - 1).</summary>
    public float RenderGapIndexDeg { get; private set; }
    public float RenderGapBetweenDeg { get; private set; }
    public float RenderGapScale { get; private set; }
    private readonly Quaternion[] _writtenIndexRot = new Quaternion[3];
    private float _writtenScale = 1f;
    // Knuckles (model points 9, 13, 17) for the next solve (SetKnuckles)
    private bool _hasKnuckles;
    private readonly Vector2[] _kuv = new Vector2[HandImageFit.Knuckles];
    private readonly float[] _kconf = new float[HandImageFit.Knuckles], _kw = new float[HandImageFit.Knuckles];
    private readonly Vector3[] _kdirs = new Vector3[HandImageFit.Knuckles];
    // Second camera for the next solve (SetSecondView)
    private bool _hasView2;
    private Pose _cam2;
    private readonly Vector2[] _uv2 = new Vector2[N];
    private readonly float[] _conf2 = new float[N], _w2 = new float[N];
    private readonly Vector3[] _dirs2 = new Vector3[N];
    // Copy of the latest solve for GloveFitDebugView
    private bool _dbgValid;
    private Pose _dbgCam;
    private readonly Vector3[] _dbgDirs = new Vector3[N];
    private readonly float[] _dbgW = new float[N];
    private readonly Vector3[] _dbgJoints = new Vector3[N];

    private int _lastFid;
    private float _lastSeenTime = -999f;     // last image where the palm points were seen
    private float _lastGoodTime = -999f;     // last result good enough to start the next solve from
    private float _depthPrior;
    private bool _hasDepthPrior;
    private float _lastDepthTime;

    private Vector3 _dispP;
    private Quaternion _dispR = Quaternion.identity;
    private readonly float[] _dispA = new float[8];
    private bool _hasDisp;
    private int _dispFrame = -1;
    private float _weight;
    private int _seenSwitches;
    private float _slowUntil;
    private bool _thumbFrozen, _indexFrozen; // finger out of frame -> keep its previous pose
    private float _forceGate = 1f;

    // One Euro filtered result (updated after every solve)
    private Vector3 _fP;
    private Quaternion _fR = Quaternion.identity;
    private readonly float[] _fA = new float[8];
    private float _fSpeedP, _fSpeedR;
    private readonly float[] _fSpeedA = new float[8];
    private Vector3 _fVel, _fAngVel;           // m/s, axis*degrees/s
    private readonly float[] _fVelA = new float[8];
    private float _fTime = -999f;              // latest filter step (reference for display extrapolation)
    private float _fTimeP, _fTimeR, _fTimeT, _fTimeI; // latest ACCEPTED position / rotation / thumb / index result
    private float _rotTrustedTime;             // latest rotation result accepted on its own trust (not by _staleFollow)
    private Quaternion _rawPrevR = Quaternion.identity; // previous raw result (to confirm jumps)
    private float _rawPrevTime = -999f;
    private Vector3 _rawAngVel;                         // angular velocity between the last two raw results (degrees/s, world axis)
    private bool _hasFilter;

    private float _initWristScale = 1f;
    private Oculus.Interaction.HandVisual _gloveVisual, _leftVisual;
    private float _leftScale;
    private Vector3 _scaleBase = Vector3.one, _scaleSet = new Vector3(-1f, -1f, -1f); // hand root size before / after _gloveScale
    private readonly float[] _shownA = new float[8];

    // --- Diagnostics (written to glove_diag by FingerUDPReceiver) ---
    public float Weight => _weight;
    public int SolvedFrameId { get; private set; }
    public float ImageError => _fit != null ? _fit.ImageError : 0f;
    public float Cost => _fit != null ? _fit.LastCost : 0f;
    public float Depth => _fit != null ? _fit.Depth : 0f;
    /// <summary>The Quest's hand depth (camera view axis, m), smoothed; 0 = none yet.</summary>
    public float DepthPrior => _hasDepthPrior ? _depthPrior : 0f;
    public float Pinch => _fit != null ? _fit.Pinch : 0f;
    public int Switches => _fit != null ? _fit.Switches : 0;
    public int Reseeds => _fit != null ? _fit.Reseeds : 0;
    /// <summary>Latest solve (see HandImageFit): fit error of the answer continuing from the previous image, the best far
    /// interpretation's cost ratio and angle, and the angle turned by switching interpretation.</summary>
    public float WarmError => _fit != null ? _fit.WarmError : 0f;
    public float FarRatio => _fit != null ? _fit.FarRatio : 0f;
    public float FarAngle => _fit != null ? _fit.FarAngle : 0f;
    public float SwitchAngle => _fit != null ? _fit.SwitchAngle : 0f;
    public float ImageMotion => _fit != null ? _fit.ImageMotion : 0f;
    public float ImageMotionMean => _fit != null ? _fit.ImageMotionMean : 0f;
    /// <summary>The image fit itself, for the replay lab's diagnostics.</summary>
    public HandImageFit Fit => _fit;
    public float SolveMs { get; private set; }
    /// <summary>Trust of the latest solve (0..1) for the wrist rotation.</summary>
    public float LastTrust { get; private set; } = 1f;
    public bool Ready => _fit != null;
    /// <summary>Kept for the glove_diag column (the hexagon plate is no longer used): always -1.</summary>
    public int DorsalUsed => -1;
    /// <summary>Current glove hand size (1 = the reference skeleton, palm about 9.9 cm).</summary>
    public float HandScale => _wrist != null ? _wrist.lossyScale.x : 0f;
    /// <summary>Age of the solved image (ms): from capture until Python's result reached Unity.</summary>
    public float FrameAgeMs { get; private set; }
    /// <summary>Like FrameAgeMs but from the camera EXPOSURE (earlier still, includes camera processing). 0 = unknown.</summary>
    public float ExposureAgeMs { get; private set; }
    /// <summary>RAW wrist solved from the latest image and that image's exposure time (Time.realtimeSinceStartup, 0 = unknown):
    /// "the real hand at capture time", to measure virtual vs real hand latency.</summary>
    public Vector3 RawWrist { get; private set; }
    public Quaternion RawRotation => _fit != null ? _fit.Rotation : Quaternion.identity;
    /// <summary>Raw solved angle k of the latest image (0-3 thumb, 4-7 index, degrees), before filtering.</summary>
    public float RawAngle(int k) => _fit != null ? _fit.Angles[k] : 0f;
    /// <summary>Hand size the solver uses (HandImageFit.Scale).</summary>
    public float RawScale => _fit != null ? _fit.Scale : 1f;
    /// <summary>The 9 virtual joints of the latest raw solve (no point offsets); false = nothing solved yet.</summary>
    public bool TryGetRawJoints(Vector3[] joints)
    {
        if (_fit == null || !_fit.HasSolution) return false;
        _fit.GetJointPoints(joints);
        return true;
    }
    public float RawExposureTime { get; private set; }
    /// <summary>Image frame of the latest raw solve.</summary>
    public int RawFrameId { get; private set; }
    /// <summary>How far the shown wrist is from the latest solve (mm / degrees): the lag added by the filters.</summary>
    public float LagMm { get; private set; }
    public float LagDeg { get; private set; }
    /// <summary>Trust of the latest solve: wrist rotation, thumb, index (0..1, before the accept / reject threshold).</summary>
    public float WristTrust { get; private set; }
    public float ThumbTrust { get; private set; }
    public float IndexTrust { get; private set; }
    /// <summary>Number of points (of 9) near / outside the image edge in the latest image.</summary>
    public int EdgePoints { get; private set; }
    /// <summary>0 = hand fully in frame, 1 = partly out (points dropped / a finger frozen), 2 = hand not seen (pose held / back to Quest).</summary>
    public int State { get; private set; } = 2;
    /// <summary>Force gate for GloveForceEsp32Output: = Weight, goes to 0 while the thumb or index pose is held (_cutForceWhenFingerFrozen).</summary>
    public float ForceWeight => _weight * _forceGate;
    public bool ThumbFrozen => _thumbFrozen;
    public bool IndexFrozen => _indexFrozen;
    /// <summary>Latest image: thumb / index hidden (points dropped, pose held), index pointing along the camera ray (middle points dropped).</summary>
    public bool ThumbHidden { get; private set; }
    public bool IndexHidden { get; private set; }
    public bool IndexPointing { get; private set; }
    /// <summary>Latest image: the thumb points were unsure and had jumped (points dropped, pose held; see _unsureThumbConfidence).</summary>
    public bool ThumbUnsure { get; private set; }


    /// <summary>Latest solve, for GloveFitDebugView: camera pose at capture, ray direction + weight of each of the
    /// 9 points (weight 0 = not used) and the raw solved joints (before filtering). Arrays must hold HandImageFit.Points.
    /// false = nothing solved yet.</summary>
    public bool TryGetDebugView(out Pose camera, Vector3[] dirs, float[] weights, Vector3[] joints)
    {
        camera = _dbgCam;
        if (!_dbgValid) return false;
        System.Array.Copy(_dbgDirs, dirs, N);
        System.Array.Copy(_dbgW, weights, N);
        System.Array.Copy(_dbgJoints, joints, N);
        return true;
    }

    private void OnEnable() => Application.onBeforeRender += CheckRenderGap;
    private void OnDisable() => Application.onBeforeRender -= CheckRenderGap;

    /// <summary>Measures RenderGapMm now (also called by GloveReplayLab).</summary>
    public void CheckRenderGap()
    {
        if (_fit == null || !_bonesWritten || _wrist == null || _index == null) { RenderGapMm = 0f; return; }
        _fit.ComputeJoints(_wrist.position, _wrist.rotation, _writtenA, _gapJoints);
        Transform b = _index.RootBone;
        float gap = 0f;
        for (int j = 5; j < 9 && b != null; j++)
        {
            gap = Mathf.Max(gap, Vector3.Distance(b.position, _gapJoints[j]));
            b = b.childCount > 0 ? b.GetChild(0) : null;
        }
        RenderGapMm = gap * 1000f;
        float di = 0f, db = 0f;
        b = _index.RootBone;
        for (int j = 0; j < 3 && b != null; j++)
        {
            di = Mathf.Max(di, Quaternion.Angle(b.localRotation, _writtenIndexRot[j]));
            b = b.childCount > 0 ? b.GetChild(0) : null;
        }
        if (_between != null)
            for (int i = 0; i < _between.Length; i++) db = Mathf.Max(db, Quaternion.Angle(_between[i].localRotation, _betweenRest[i]));
        RenderGapIndexDeg = di;
        RenderGapBetweenDeg = db;
        RenderGapScale = _wrist.lossyScale.x / Mathf.Max(_writtenScale, 1e-6f) - 1f;
    }

    /// <summary>Called by FingerUDPReceiver right after creating the five finger kinematics (rig in its rest pose).</summary>
    public void Initialize(FingerUDPReceiver receiver, Transform wrist, FingerChainFitter thumb, FingerChainFitter index,
                           Transform[] knuckles = null)
    {
        _receiver = receiver;
        _wrist = wrist;
        _thumb = thumb;
        _index = index;
        if (wrist == null || thumb == null || index == null) return;
        _fit = new HandImageFit(wrist, thumb, index);
        _fit.SetKnuckleJoints(wrist, knuckles);
        // TEMPORARILY OFF (30/10): FingerChainFitter.SetLengthScale does not exist yet (unfinished change) -> build failed.
        // thumb.SetLengthScale(_thumbLength);
        // index.SetLengthScale(_indexLength);
        HandImageFit.WristPointLocal = new Vector3(0f, 0f, -_wristPointDown);
        _initWristScale = Mathf.Max(wrist.lossyScale.x, 1e-4f);
        
        _gloveVisual = receiver.GetComponent<Oculus.Interaction.HandVisual>();

        var list = new System.Collections.Generic.List<Transform>();
        foreach (Transform root in new[] { thumb.RootBone, index.RootBone })
            for (Transform t = root.parent; t != null && t != wrist; t = t.parent)
                if (!list.Contains(t)) list.Add(t);
        _between = list.ToArray();
        _betweenRest = new Quaternion[_between.Length];
        for (int i = 0; i < _between.Length; i++) _betweenRest[i] = _between[i].localRotation;

        // Rest POSITION of every hand joint below the wrist (rig in its rest pose here, before HandVisual's first update)
        var joints = new System.Collections.Generic.List<Transform>();
        foreach (Transform t in wrist.GetComponentsInChildren<Transform>(true))
            if (t != wrist && t.name.StartsWith("XRHand_")) joints.Add(t);
        _restJoints = joints.ToArray();
        _restJointPos = new Vector3[_restJoints.Length];
        for (int i = 0; i < _restJoints.Length; i++) _restJointPos[i] = _restJoints[i].localPosition;
        _thumbChain = Chain(thumb.RootBone);
        _indexChain = Chain(index.RootBone);
    }

    /// <summary>Builds the virtual hand for this frame (questPos/Rot = the wrist HandVisual has just written).
    /// holdLonger = holding an object while data is lost -> keep the last pose longer (so the object is not dropped).</summary>
    public void Drive(Vector3 questPos, Quaternion questRot, bool dataValid, bool holdLonger = false)
    {
        if (_fit == null) return;
        ApplyHandScale();
        if (dataValid) TrySolveNewFrame();
        if (Time.frameCount != _dispFrame)
        {
            _dispFrame = Time.frameCount;
            StepDisplay(Time.time, Time.deltaTime, holdLonger);
        }
        WriteBones(questPos, questRot);
    }

    /// <summary>One rendered frame: blend weight, hand state and the display smoothing towards the filtered result.
    /// Also called by GloveReplayLab (Editor) to replay recordings with the headset's code.</summary>
    public void StepDisplay(float now, float dt, bool holdLonger = false)
    {
        bool fresh = _hasFilter && (now - _lastSeenTime <= _holdSeconds || holdLonger);
        _weight = Mathf.MoveTowards(_weight, fresh ? 1f : 0f, dt / Mathf.Max(_blendSeconds, 1e-3f));
        bool frozen = _thumbFrozen || _indexFrozen;
        _forceGate = _cutForceWhenFingerFrozen && frozen ? 0f : 1f; // GloveForceEsp32Output smooths the gate itself
        State = !fresh ? 2 : (EdgePoints > 0 || frozen ? 1 : 0);
        if (_hasFilter)
        {
            if (!_hasDisp || _weight <= 0.001f)
            {
                _dispP = _holdP = _fP;
                _dispR = _holdR = _fR;
                _turnSpeed = 0f;
                System.Array.Copy(_fA, _dispA, 8);
                System.Array.Copy(_fA, _holdA, 8);
                _hasDisp = true;
            }
            else
            {
                // The solver just switched interpretation (a clearly different hand pose): glide a bit slower
                if (_fit.Switches != _seenSwitches)
                {
                    _seenSwitches = _fit.Switches;
                    _slowUntil = now + _switchSeconds;
                }
                float tau = now < _slowUntil ? _switchSeconds * 0.5f : _displaySeconds;
                float a = 1f - Mathf.Exp(-dt / Mathf.Max(tau, 1e-3f));
                // Target = the filtered result, pushed on along the velocity since the last solve
                float ahead = Mathf.Clamp(now - _fTime, 0f, _maxExtrapolateSeconds);
                float aheadR = _extrapolateRotation * ahead;
                Vector3 tgtP = _fP + _extrapolate * ahead * _fVel;
                Quaternion tgtR = Quaternion.AngleAxis(_fAngVel.magnitude * aheadR, _fAngVel.normalized) * _fR;
                // Rope: the held pose only moves when the target gets further away than the rope length
                Vector3 dP = tgtP - _holdP;
                if (dP.magnitude > _holdPosition) _holdP = tgtP - dP.normalized * _holdPosition;
                float dR = Quaternion.Angle(_holdR, tgtR);
                if (dR > _holdRotation) _holdR = Quaternion.RotateTowards(_holdR, tgtR, dR - _holdRotation);
                for (int k = 0; k < 8; k++)
                {
                    float tgtA = _fA[k] + aheadR * _fVelA[k];
                    _holdA[k] = Mathf.Clamp(_holdA[k], tgtA - _holdAngle, tgtA + _holdAngle);
                }
                _dispP = Vector3.Lerp(_dispP, _holdP, a);
                // Rotation: the same first-order follow (gap / tau per second), but capped in speed and acceleration (big turns glide)
                float gapR = Quaternion.Angle(_dispR, _holdR);
                float want = gapR / Mathf.Max(tau, 1e-3f);
                if (_maxTurnSpeed > 0f) want = Mathf.Min(want, _maxTurnSpeed);
                _turnSpeed = want > _turnSpeed && _turnAccel > 0f ? Mathf.MoveTowards(_turnSpeed, want, _turnAccel * dt) : want;
                _dispR = _maxTurnSpeed > 0f || _turnAccel > 0f
                    ? Quaternion.RotateTowards(_dispR, _holdR, _turnSpeed * dt)
                    : Quaternion.Slerp(_dispR, _holdR, a);
                for (int k = 0; k < 8; k++) _dispA[k] = Mathf.Lerp(_dispA[k], _holdA[k], a);
            }
            LagMm = Vector3.Distance(_dispP, _fit.Position) * 1000f;
            LagDeg = Quaternion.Angle(_dispR, _fit.Rotation);
        }
    }

    /// <summary>The wrist pose being shown (before the blend with the Quest hand); false = nothing shown yet.</summary>
    public bool TryGetShownWrist(out Vector3 position, out Quaternion rotation)
    {
        position = _dispP;
        rotation = _dispR;
        return _hasDisp;
    }

    /// <summary>Writes the shown pose to the bones (on every call -- HandVisual may have just overwritten them).
    /// Wrist: blend image hand &lt;-&gt; Quest hand (questPos/Rot) by Weight. Fingers: always the image pose (the last good pose when
    /// the hand is lost); the Quest cannot see gloved fingers.</summary>
    public void WriteBones(Vector3 questPos, Quaternion questRot)
    {
        float w = _hasDisp ? _weight : 0f;
        float wf = _hasDisp ? 1f : 0f;
        if (wf > 0f)
        {
            for (int i = 0; i < _between.Length; i++)
                _between[i].localRotation = _betweenRest[i];
            // HandVisual writes every joint's local POSITION from the Quest's own (gloved) hand tracking, which we only override in
            // rotation: on the headset the index bones sat 23-26 mm from where the solver put them (glove_diag 30/10 17:12, rgap_mm;
            // replay lab without HandVisual: 0.0), the finger looked cut short and off to the side. Back to the rig's rest positions.
            for (int i = 0; i < _restJoints.Length; i++)
                _restJoints[i].localPosition = _restJointPos[i];
        }
        if (w > 0f)
            _wrist.SetPositionAndRotation(Vector3.Lerp(questPos, _dispP, w), Quaternion.Slerp(questRot, _dispR, w));
        float[] shown = _naturalFingerShape ? NaturalShape(_dispA) : _dispA;
        System.Array.Copy(shown, _writtenA, 8);
        _bonesWritten = wf > 0f;
        SetFingers(_writtenA, wf);
        if (wf > 0f) KeepTipsApart(_writtenA, wf);
        // What was just written, to see later what changed before rendering (CheckRenderGap)
        Transform ib = _index.RootBone;
        for (int j = 0; j < 3; j++) { _writtenIndexRot[j] = ib != null ? ib.localRotation : Quaternion.identity; ib = ib != null && ib.childCount > 0 ? ib.GetChild(0) : null; }
        _writtenScale = _wrist.lossyScale.x;
    }

    /// <summary>Replay lab: puts the wrist and the thumb / index bones in any HandImageFit pose (e.g. one of its starting guesses).</summary>
    public void WriteSolverPose(Vector3 position, Quaternion rotation, float[] a)
    {
        _wrist.SetPositionAndRotation(position, rotation);
        SetFingers(a, 1f);
    }

    private void SetFingers(float[] a, float wf)
    {
        _thumb.SetAngles(a[0], a[1], a[2], a[3]);
        _index.SetAngles(a[4], a[5], a[6], a[7]);
        _thumb.Apply(wf);
        _index.Apply(wf);
    }

    /// <summary>Pinch surface stop: when the thumb's and index's last two segments are closer than the fingers' thickness
    /// (_tipSurfaceGap), opens both fingers back towards HandImageFit's open pose just enough that they touch (bisection on the
    /// open -> shown blend). The model sees the real fingertips together, but the virtual bones run through the middle of the fingers,
    /// so following them exactly makes the skins pass through each other. a = the written angles, updated in place.</summary>
    private void KeepTipsApart(float[] a, float wf)
    {
        TipOpenBack = 0f;
        TipGapRawMm = TipGapMm = TipGap() * 1000f;
        float minGap = _tipSurfaceGap * _wrist.lossyScale.x;
        if (_tipSurfaceGap <= 0f || TipGapRawMm * 0.001f >= minGap) return;
        System.Array.Copy(a, _tipShown, 8);
        for (int k = 0; k < 8; k++) _tipOpen[k] = HandImageFit.OpenPoseAngle(k);
        SetFingers(_tipOpen, wf);
        if (TipGap() < minGap) { SetFingers(_tipShown, wf); return; } // even the open pose touches (odd thumb pose): leave it
        float lo = 0f, hi = 1f; // fraction of the way from the open pose to the shown pose
        for (int it = 0; it < 10; it++)
        {
            float mid = 0.5f * (lo + hi);
            for (int k = 0; k < 8; k++) a[k] = Mathf.Lerp(_tipOpen[k], _tipShown[k], mid);
            SetFingers(a, wf);
            if (TipGap() >= minGap) lo = mid; else hi = mid;
        }
        for (int k = 0; k < 8; k++) a[k] = Mathf.Lerp(_tipOpen[k], _tipShown[k], lo);
        SetFingers(a, wf);
        TipOpenBack = 1f - lo;
        TipGapMm = TipGap() * 1000f;
    }

    /// <summary>Smallest distance between the thumb's last two segments and the index's last two (centre lines, world, m).</summary>
    private float TipGap()
    {
        float d = float.MaxValue;
        for (int i = 1; i <= 2; i++)
            for (int j = 1; j <= 2; j++)
                d = Mathf.Min(d, SegmentDistance(_thumbChain[i].position, _thumbChain[i + 1].position,
                                                 _indexChain[j].position, _indexChain[j + 1].position));
        return d;
    }

    /// <summary>The chain from root down through first children: [root, child, grandchild, tip].</summary>
    private static Transform[] Chain(Transform root)
    {
        var c = new Transform[4];
        c[0] = root;
        for (int i = 1; i < 4; i++) c[i] = c[i - 1] != null && c[i - 1].childCount > 0 ? c[i - 1].GetChild(0) : c[i - 1];
        return c;
    }

    /// <summary>Distance between segments p1-q1 and p2-q2 (closest points, clamped to both segments).</summary>
    private static float SegmentDistance(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
    {
        Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
        float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
        float s, t;
        if (a < 1e-12f && e < 1e-12f) return r.magnitude;
        if (a < 1e-12f) { s = 0f; t = Mathf.Clamp01(f / e); }
        else
        {
            float c = Vector3.Dot(d1, r);
            if (e < 1e-12f) { t = 0f; s = Mathf.Clamp01(-c / a); }
            else
            {
                float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                s = denom > 1e-12f ? Mathf.Clamp01((b * f - c * e) / denom) : 0f;
                t = (b * s + f) / e;
                if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
            }
        }
        return (p1 + d1 * s - (p2 + d2 * t)).magnitude;
    }

    /// <summary>Display-only reshaping of the 8 finger angles (see _naturalFingerShape): index straight when the real finger is straight,
    /// distal joint coupled to the middle joint, limited sideways spread; thumb joints never bend backwards.</summary>
    private float[] NaturalShape(float[] src)
    {
        System.Array.Copy(src, _shownA, 8);
        // Thumb: [0] spread, [1] base, [2] middle (MCP), [3] distal (IP) -- no backward bending at MCP / IP
        _shownA[2] = Mathf.Max(_shownA[2], 0f);
        _shownA[3] = Mathf.Max(_shownA[3], 0f);
        // Index: [4] spread, [5] base (MCP), [6] middle (PIP), [7] distal (DIP)
        _shownA[4] = Mathf.Clamp(_shownA[4], -_indexSpreadLimit, _indexSpreadLimit);
        _shownA[5] = Unbias(_shownA[5], _indexStraightBias.x, _index.MaxAngle(1));
        _shownA[6] = Unbias(_shownA[6], _indexStraightBias.y, _index.MaxAngle(2));
        _shownA[7] = Mathf.Clamp(_shownA[7], _indexDistalRatio.x * _shownA[6], _indexDistalRatio.y * _shownA[6]);
        return _shownA;
    }

    /// <summary>Removes a constant flexion bias: bias -> 0, max stays max, values below the bias become 0 (straight).</summary>
    private static float Unbias(float angle, float bias, float max)
    {
        if (bias <= 0f || max <= bias) return angle;
        return Mathf.Max(0f, angle - bias) * max / (max - bias);
    }

    /// <summary>Glove hand size from the bare left hand times _gloveScale, then tells the solver the current size (HandVisual resets the
    /// hand root scale every frame; this runs AFTER HandVisual, so it can overwrite it). Also called by GloveReplayLab (Editor).</summary>
    public void ApplyHandScale()
    {
        Transform hand = _gloveVisual != null ? _gloveVisual.Root : null;
        if (hand != null && hand.localScale != _scaleSet) _scaleBase = hand.localScale; // someone else (HandVisual) set a new size
        if (_useLeftHandScale && hand != null)
        {
            if (_leftVisual == null && Time.frameCount % 60 == 0)
            {
                foreach (var hv in FindObjectsByType<Oculus.Interaction.HandVisual>(FindObjectsInactive.Exclude))
                    if (hv != _gloveVisual && hv.Hand != null && hv.Hand.Handedness == Oculus.Interaction.Input.Handedness.Left)
                    {
                        _leftVisual = hv;
                        break;
                    }
            }
            var left = _leftVisual != null ? _leftVisual.Hand : null;
            if (left != null && left.IsTrackedDataValid && left.Scale > 0.6f && left.Scale < 1.4f) _leftScale = left.Scale;
            if (_leftScale > 0f)
            {
                float parent = hand.parent != null ? Mathf.Max(hand.parent.lossyScale.x, 1e-4f) : 1f;
                _scaleBase = Vector3.one * (_leftScale / parent);
            }
        }
        if (hand != null)
        {
            hand.localScale = _scaleBase * _gloveScale;
            _scaleSet = hand.localScale;
        }
        _fit.SetScale(_wrist.lossyScale.x / _initWristScale);
    }

    private bool InFrame(Vector2 uv) =>
        uv.x >= _edgeMargin && uv.x <= 1f - _edgeMargin && uv.y >= _edgeMargin && uv.y <= 1f - _edgeMargin;

    private readonly Vector2[] _kuvIn = new Vector2[HandImageFit.Knuckles];
    private readonly float[] _kconfIn = new float[HandImageFit.Knuckles];
    private readonly Vector3[] _kdirsIn = new Vector3[HandImageFit.Knuckles];

    private void TrySolveNewFrame()
    {
        if (!_receiver.TryGetPixelPoints(out int fid, _uv, _conf, out _, out _, _kuvIn, _kconfIn) || fid == _lastFid) return;
        _lastFid = fid;
        if (_streamer == null) _streamer = FindAnyObjectByType<GloveLiveStreamer>();
        if (_streamer == null || !_streamer.TryGetFramePose(fid, out Pose cam)) return;
        if (_streamer.TryGetFrameAge(fid, out float age)) FrameAgeMs = age * 1000f;
        for (int i = 0; i < N; i++)
        {
            if (!_streamer.TryGetFrameRay(fid, _uv[i], out Ray ray)) return;
            _dirs[i] = ray.direction;
        }
        bool knuckles = false;
        for (int k = 0; k < HandImageFit.Knuckles; k++)
        {
            _kdirsIn[k] = Vector3.forward;
            if (_kconfIn[k] <= 0f) continue;
            if (!_streamer.TryGetFrameRay(fid, _kuvIn[k], out Ray ray)) { _kconfIn[k] = 0f; continue; }
            _kdirsIn[k] = ray.direction;
            knuckles = true;
        }
        if (knuckles) SetKnuckles(_kuvIn, _kconfIn, _kdirsIn);
        bool hasHint = _streamer.TryGetFrameHint(fid, out Vector3 center, out _);
        if (!SolveImage(Time.time, fid, cam, _uv, _conf, _dirs, hasHint, center)) return;
        // "Real hand at capture time" stamp: raw result + exposure time
        if (_streamer.TryGetFrameExposureTime(fid, out float exposure))
        {
            RawExposureTime = exposure;
            ExposureAgeMs = (Time.realtimeSinceStartup - exposure) * 1000f;
        }
        else RawExposureTime = ExposureAgeMs = 0f;
    }

    /// <summary>Solves one image result and runs the filter step. uv = the 9 points (image fractions, top-left origin), conf = their
    /// confidence, dirs = ray directions from the camera at capture (cam), hintCenter = the Quest's hand centre at capture (depth hint).
    /// false = not solved. Also called by GloveReplayLab (Editor) to replay recordings with the headset's code.</summary>
    /// <summary>The same 9 points seen by the second passthrough camera, used by the NEXT SolveImage only: two views measure each
    /// joint's depth instead of guessing it (cam = that camera's pose at capture time, dirs = world rays).</summary>
    public void SetSecondView(Pose cam, Vector2[] uv, float[] conf, Vector3[] dirs)
    {
        _cam2 = cam;
        System.Array.Copy(uv, _uv2, N);
        System.Array.Copy(conf, _conf2, N);
        System.Array.Copy(dirs, _dirs2, N);
        _hasView2 = true;
    }

    /// <summary>The model's middle / ring / little finger base points (9, 13, 17) of the same image, used by the NEXT SolveImage only
    /// (uv = image fractions, conf = confidence, dirs = world rays from the camera at capture).</summary>
    public void SetKnuckles(Vector2[] uv, float[] conf, Vector3[] dirs)
    {
        System.Array.Copy(uv, _kuv, HandImageFit.Knuckles);
        System.Array.Copy(conf, _kconf, HandImageFit.Knuckles);
        System.Array.Copy(dirs, _kdirs, HandImageFit.Knuckles);
        _hasKnuckles = true;
    }

    public bool SolveImage(float now, int fid, Pose cam, Vector2[] uv, float[] conf, Vector3[] dirs, bool hasHint, Vector3 hintCenter)
    {
        if (_fit == null) return false;
        if (uv != _uv) System.Array.Copy(uv, _uv, N);
        if (conf != _conf) System.Array.Copy(conf, _conf, N);
        if (dirs != _dirs) System.Array.Copy(dirs, _dirs, N);

        // Points near / outside the image edge: the model guesses instead of seeing -> weight 0, treated as confidence 0
        int inFrame = 0, palmIn = 0, thumbIn = 0, indexIn = 0, edge = 0;
        for (int i = 0; i < N; i++)
        {
            bool inside = !_rejectEdgePoints || InFrame(_uv[i]);
            if (inside)
            {
                inFrame++;
                if (i == 0 || i == 1 || i == 5) palmIn++;
                if (i >= 1 && i <= 4) thumbIn++;
                else if (i >= 5) indexIn++;
            }
            else edge++;
            _confIn[i] = inside ? _conf[i] : 0f;
            float c = inside && _conf[i] >= _minConfidence ? 1f : 0f;
            _w[i] = i == 1 ? c * _thumbBaseWeight : c;
        }
        EdgePoints = edge;
        // Fingers hidden behind the hand (recording 31/10 15:17, two fingers pointing forward: thumb confidence ~0.25 dragged the mean
        // under 0.5, every image was dropped, the hand stopped and the Quest hand took over although the palm was seen fine)
        ThumbHidden = FingerHidden(1, 4);
        IndexHidden = FingerHidden(5, 8);
        ThumbUnsure = ThumbJumpedUnsure(now, ThumbHidden, out bool baseJumped);
        bool thumbOut = ThumbHidden || ThumbUnsure;
        IndexPointing = !IndexHidden && IndexPointsAlongRay(IndexPointing, !thumbOut);
        int counted = 0;
        float meanConf = 0f;
        for (int i = 0; i < N; i++)
        {
            bool drop = (thumbOut && i >= 2 && i <= 4) || (baseJumped && i == 1) || (IndexHidden && i >= 6) ||
                        (IndexPointing && (i == 6 || i == 7));
            if (drop)
            {
                _w[i] = 0f;
                // pointing: the confidences still rate the index (tip) seen; thumb base: it still rates the palm seen
                if (i != 1 && (!IndexPointing || i < 6)) _confIn[i] = 0f;
                if (!_rejectEdgePoints || InFrame(_uv[i])) inFrame--;
                continue;
            }
            meanConf += _conf[i];
            counted++;
        }
        meanConf /= Mathf.Max(counted, 1);
        bool partial = thumbOut || IndexHidden || IndexPointing;
        bool glove = meanConf >= _minMeanConfidence ||
                     (partial && (_conf[0] + _conf[1] + _conf[5]) / 3f >= _palmConfidenceWhenHidden);
        int minIn = partial && palmIn == 3 ? Mathf.Min(_minInFramePoints, 3) : _minInFramePoints;
        if (!glove || (_rejectEdgePoints && (inFrame < minIn || palmIn == 0)))
        {
            // Too few really visible points -> no solve (it would give a twisted hand); does not count as "hand seen"
            WristTrust = ThumbTrust = IndexTrust = 0f;
            return false;
        }
        _thumbFrozen = (_rejectEdgePoints && thumbIn < _minFingerPoints) || thumbOut;
        _indexFrozen = (_rejectEdgePoints && indexIn < _minFingerPoints) || IndexHidden;

        // Hand depth from the Quest AT CAPTURE TIME (hand centre = middle finger base), averaged over time
        if (hasHint)
        {
            float z = Vector3.Dot(hintCenter - cam.position, cam.rotation * Vector3.forward);
            if (z > 0.08f && z < 1.2f)
            {
                float since = now - _lastDepthTime;
                _depthPrior = !_hasDepthPrior || since > 2f ? z
                    : Mathf.Lerp(_depthPrior, z, 1f - Mathf.Exp(-since / Mathf.Max(_depthPriorSeconds, 1e-3f)));
                _hasDepthPrior = true;
                _lastDepthTime = now;
            }
        }

        // Start from the previous answer only while it is still good (a bad starting point easily gets stuck in a wrong pose;
        // HandImageFit also tries every interpretation again when the warm answer fits badly)
        bool warm = now - _lastGoodTime <= _warmSeconds;
        if (_hasKnuckles)
        {
            for (int k = 0; k < HandImageFit.Knuckles; k++)
                _kw[k] = (!_rejectEdgePoints || InFrame(_kuv[k])) && _kconf[k] >= _minConfidence ? 1f : 0f;
            _fit.SetKnuckleView(_kdirs, _kw);
            _hasKnuckles = false;
        }
        if (_hasView2)
        {
            for (int i = 0; i < N; i++)
                _w2[i] = (!_rejectEdgePoints || InFrame(_uv2[i])) && _conf2[i] >= _minConfidence ? (i == 1 ? _thumbBaseWeight : 1f) : 0f;
            _fit.SetSecondView(_cam2.position, _cam2.rotation, _dirs2, _w2);
            _hasView2 = false;
        }
        _fit.ImageMotion = SurePointMotion(now);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool ok = _fit.Solve(cam.position, cam.rotation, _dirs, _w, _hasDepthPrior ? _depthPrior : 0f, warm);
        SolveMs = (float)sw.Elapsed.TotalMilliseconds;
        if (!ok) return false;
        _dbgValid = true;
        _dbgCam = cam;
        System.Array.Copy(_dirs, _dbgDirs, N);
        System.Array.Copy(_w, _dbgW, N);
        _fit.GetModelPoints(_dbgJoints);
        RawWrist = _fit.Position;
        RawFrameId = fid;

        bool seen = PalmConfTrust() >= _seenTrust;
        if (!_hasFilter || now - _lastSeenTime > _holdSeconds)
        {
            // Restart (first time / after losing the hand): needs the palm seen, then starts from this result
            LastTrust = WristTrust = ErrTrust() * Mathf.Max(PalmConfTrust(), 0.3f);
            if (!seen) return true;
            ResetFilter(now, _hasFilter);
        }
        else FilterStep(now);
        if (seen) _lastSeenTime = now;
        if (LastTrust >= _rejectBelow) _lastGoodTime = now;
        SolvedFrameId = fid;
        return true;
    }

    /// <summary>Finger [first..last] (thumb 1-4, index 5-8) hidden: low mean confidence, or its chain on the image implausibly long
    /// (the model guessing, points scattered).</summary>
    private bool FingerHidden(int first, int last)
    {
        float conf = 0f, len = 0f;
        for (int i = first; i <= last; i++) conf += _conf[i];
        if (_hiddenFingerConfidence > 0f && conf / (last - first + 1) < _hiddenFingerConfidence) return true;
        float palm = Vector2.Distance(_uv[0], _uv[5]);
        if (palm < 1e-4f || _hiddenFingerImageLength <= 0f) return false;
        for (int i = first; i < last; i++) len += Vector2.Distance(_uv[i], _uv[i + 1]);
        return len > _hiddenFingerImageLength * palm;
    }

    // Rays of the points the model was sure of in the previous solved image (SurePointMotion)
    private readonly Vector3[] _prevDirs = new Vector3[N];
    private readonly bool[] _prevSure = new bool[N];
    private float _prevDirsTime = -999f;

    /// <summary>How far the points the model is sure of (used in this solve, confidence at least _unsureThumbConfidence) moved since
    /// the previous solved image: largest angle between a point's two rays over the angle between the wrist and index base rays
    /// (= palm lengths on the image; world rays, so turning the head does not count). Huge = unknown (no recent image, or fewer
    /// than two such points). For HandImageFit.ImageMotion: a still image gives no reason to turn the hand over. Also sets
    /// HandImageFit.ImageMotionMean (the mean over those points; see HandImageFit.StillHoldGain).</summary>
    private float SurePointMotion(float now)
    {
        float palm = Vector3.Angle(_dirs[0], _dirs[5]);
        float sureFrom = _unsureThumbConfidence > 0f ? _unsureThumbConfidence : 0.5f;
        bool recent = now - _prevDirsTime <= _warmSeconds;
        float motion = 0f, sum = 0f;
        int common = 0;
        for (int i = 0; i < N; i++)
        {
            bool sure = _w[i] > 0f && _conf[i] >= sureFrom;
            if (sure && _prevSure[i] && recent && palm > 1e-3f)
            {
                float moved = Vector3.Angle(_dirs[i], _prevDirs[i]) / palm;
                motion = Mathf.Max(motion, moved);
                sum += moved;
                common++;
            }
            _prevSure[i] = sure;
            _prevDirs[i] = _dirs[i];
        }
        _prevDirsTime = now;
        _fit.ImageMotionMean = common >= 2 ? sum / common : 1e9f;
        return common >= 2 ? motion : 1e9f;
    }

    // Where the thumb points (1-4) were last accepted, and the unsure reading waiting to be confirmed, in the palm frame
    private readonly Vector2[] _thumbRef = new Vector2[4], _thumbWait = new Vector2[4], _thumbNow = new Vector2[4];
    private bool _hasThumbRef, _hasThumbWait;
    private float _thumbWaitSince, _thumbWaitTime;

    /// <summary>Unsure thumb points that jumped (see _unsureThumbConfidence): true = leave them out of this solve.
    /// baseJumped = the thumb base (point 1) is one of them: it leaves the solve too, also when the thumb is already hidden.</summary>
    private bool ThumbJumpedUnsure(float now, bool hidden, out bool baseJumped)
    {
        baseJumped = false;
        if (_unsureThumbConfidence <= 0f || _unsureThumbJump <= 0f) return false;
        // Palm frame: origin = wrist point, x along wrist -> index base, unit = that length
        Vector2 a = _uv[5] - _uv[0];
        float len = a.magnitude;
        if (len < 1e-4f) return false;
        Vector2 ex = a / len, ey = new Vector2(-ex.y, ex.x);
        float conf = 0f;
        for (int k = 0; k < 4; k++)
        {
            Vector2 d = _uv[1 + k] - _uv[0];
            _thumbNow[k] = new Vector2(Vector2.Dot(d, ex), Vector2.Dot(d, ey)) / len;
            conf += _conf[1 + k];
        }
        conf *= 0.25f;
        // Nothing to compare with after the hand was lost: start again from this image
        if (!_hasFilter || now - _lastSeenTime > _holdSeconds) _hasThumbRef = _hasThumbWait = false;
        if (hidden)
        {
            // Hidden thumb: only its base point is still used, and it may not jump either
            baseJumped = _hasThumbRef && _conf[1] < _unsureThumbConfidence &&
                         Vector2.Distance(_thumbNow[0], _thumbRef[0]) > _unsureThumbJump;
            _hasThumbWait = false;
            return false;
        }
        bool accept = conf >= _unsureThumbConfidence || !_hasThumbRef || ThumbDistance(_thumbNow, _thumbRef) <= _unsureThumbJump;
        if (!accept)
        {
            // Unsure and away from the last accepted place: wait until consecutive readings agree for long enough
            if (!_hasThumbWait || now - _thumbWaitTime > 0.5f || ThumbDistance(_thumbNow, _thumbWait) > _unsureThumbJump)
                _thumbWaitSince = now;
            System.Array.Copy(_thumbNow, _thumbWait, 4);
            _thumbWaitTime = now;
            _hasThumbWait = true;
            accept = now - _thumbWaitSince >= _unsureThumbConfirmSeconds;
        }
        if (!accept) { baseJumped = true; return true; }
        System.Array.Copy(_thumbNow, _thumbRef, 4);
        _hasThumbRef = true;
        _hasThumbWait = false;
        return false;
    }

    /// <summary>Largest distance between the same thumb point in two readings (palm lengths).</summary>
    private static float ThumbDistance(Vector2[] p, Vector2[] q)
    {
        float d = 0f;
        for (int k = 0; k < 4; k++) d = Mathf.Max(d, Vector2.Distance(p[k], q[k]));
        return d;
    }

    /// <summary>Index pointing along the camera ray: its outer points collapsed onto the fingertip ring (tip seen). Once on, stays on
    /// until the outer segments are twice the threshold (the measure hovers around it while pointing) or the tips meet in a pinch.</summary>
    private bool IndexPointsAlongRay(bool wasPointing, bool thumbSeen)
    {
        if (_pointingTipPart <= 0f || _conf[8] < _minConfidence || (_rejectEdgePoints && !InFrame(_uv[8]))) return false;
        float palm = Vector2.Distance(_uv[0], _uv[5]);
        if (palm < 1e-4f) return false;
        if (thumbSeen && Vector2.Distance(_uv[4], _uv[8]) <= _pointingPinchGap * palm) return false; // a hidden thumb's points often sit on the index tip
        float tip = Vector2.Distance(_uv[6], _uv[7]) + Vector2.Distance(_uv[7], _uv[8]);
        return tip < _pointingTipPart * (wasPointing ? 2f : 1f) * palm;
    }

    /// <summary>Trust from the image error (1 = good, 0 = too bad).</summary>
    private float ErrTrust() => Mathf.Clamp01((_errBad - _fit.ImageError) / Mathf.Max(_errBad - _errGood, 1e-4f));

    /// <summary>Restarts the filter from the current solve (first time, or after losing the hand for long).</summary>
    /// <param name="keepUnsureFingers">Hand lost for long and seen again: fingers the model is unsure about KEEP their previous pose
    /// (blended by confidence) instead of jumping to the result.</param>
    private void ResetFilter(float now, bool keepUnsureFingers = false)
    {
        _fP = _fit.Position;
        _fR = _fit.Rotation;
        if (keepUnsureFingers)
        {
            float wT = _thumbFrozen ? 0f : ConfTrust(1, 4), wI = _indexFrozen ? 0f : ConfTrust(5, 8);
            for (int k = 0; k < 8; k++) _fA[k] = Mathf.Lerp(_fA[k], _fit.Angles[k], k < 4 ? wT : wI);
        }
        else System.Array.Copy(_fit.Angles, _fA, 8);
        _rawPrevR = _fit.Rotation;
        _rawPrevTime = now;
        _rawAngVel = Vector3.zero;
        _fSpeedP = _fSpeedR = 0f;
        System.Array.Clear(_fSpeedA, 0, 8);
        _fVel = _fAngVel = Vector3.zero;
        System.Array.Clear(_fVelA, 0, 8);
        _fTime = _fTimeP = _fTimeR = _fTimeT = _fTimeI = _rotTrustedTime = now;
        _hasFilter = true;
    }

    /// <summary>One One Euro filter step for a new solve. Position, rotation, thumb and index are judged separately: trust below
    /// _rejectBelow (or an unconfirmed rotation jump, or a frozen finger) -> that part waits; accepted -> followed at the One Euro
    /// rate times max(trust, _acceptFloor). The wrist POSITION always follows at least at _positionFloor while the palm is seen.
    /// Each part's time step counts from its latest accepted result, so the first good result after a few dropped ones pulls it
    /// to the right place at once.</summary>
    private void FilterStep(float now)
    {
        Vector3 p = _fit.Position;
        Quaternion r = _fit.Rotation;
        float err = ErrTrust(), palm = PalmConfTrust();
        // Confirmed = close to the previous raw result, or to where the previous two raw results were turning (a fast wrist turn moves
        // more than _confirmDegrees between images: recording 30/10 16:03, every result of a turn counted as a jump and the virtual
        // hand stood still until the turn ended)
        float dtRaw = now - _rawPrevTime;
        Quaternion ahead = Quaternion.AngleAxis(_rawAngVel.magnitude * dtRaw, _rawAngVel.normalized) * _rawPrevR;
        bool confirmed = dtRaw < _confirmSeconds &&
                         (Quaternion.Angle(r, _rawPrevR) < _confirmDegrees || Quaternion.Angle(r, ahead) < _confirmDegrees);
        bool jump = Quaternion.Angle(r, _fR) > _jumpDegrees && !confirmed;
        _rawAngVel = dtRaw > 1e-3f && dtRaw < _confirmSeconds ? AngularVelocity(_rawPrevR, r, dtRaw) : Vector3.zero;
        _rawPrevR = r;
        _rawPrevTime = now;

        float rotTrust = err * Mathf.Max(palm, 0.3f);
        float tT = _thumbFrozen ? 0f : err * ConfTrust(1, 4);
        float tI = _indexFrozen ? 0f : err * ConfTrust(5, 8);
        LastTrust = WristTrust = rotTrust;
        ThumbTrust = tT;
        IndexTrust = tI;

        float aP = palm >= _seenTrust ? Mathf.Max(Accept(rotTrust), _positionFloor) : 0f;
        if (aP > 0f)
        {
            float te = Mathf.Max(now - _fTimeP, 1e-3f);
            _fSpeedP = Mathf.Lerp(_fSpeedP, Vector3.Distance(p, _fP) / te, OneEuroAlpha(te, _speedCutoff));
            Vector3 newP = Vector3.Lerp(_fP, p, OneEuroAlpha(te, _minCutoff + _betaPosition * _fSpeedP) * aP);
            _fVel = Vector3.Lerp(_fVel, (newP - _fP) / te, 0.5f);
            _fP = newP;
            _fTimeP = now;
        }
        else _fVel = Vector3.zero; // do not extrapolate along an old velocity while results are being dropped

        float aR = jump ? 0f : Accept(rotTrust);
        if (aR > 0f) _rotTrustedTime = now;
        // Rotation held for long although consecutive results agree: follow them slowly instead of freezing
        else if (confirmed && palm >= _seenTrust && now - _rotTrustedTime > _maxRotationWait) aR = _staleFollow;
        if (aR > 0f)
        {
            float te = Mathf.Max(now - _fTimeR, 1e-3f);
            _fSpeedR = Mathf.Lerp(_fSpeedR, Quaternion.Angle(r, _fR) / te, OneEuroAlpha(te, _speedCutoff));
            // A big change confirmed by consecutive images (a real turn, e.g. the palm turned over): take it at once; the display
            // glides there (_maxTurnSpeed). No velocity from it: extrapolating a 120-degree jump would overshoot.
            bool commit = _commitConfirmedTurns && confirmed && Quaternion.Angle(r, _fR) > _jumpDegrees;
            Quaternion newR = commit ? r : Quaternion.Slerp(_fR, r, OneEuroAlpha(te, _minCutoff + _betaRotation * _fSpeedR) * aR);
            _fAngVel = commit ? Vector3.zero : Vector3.Lerp(_fAngVel, AngularVelocity(_fR, newR, te), 0.5f);
            _fR = newR;
            _fTimeR = now;
        }
        else if (jump && _unconfirmedTurnFollow > 0f && rotTrust >= _rejectBelow)
        {
            // Unconfirmed jump: start turning towards it a little (no velocity, no speed estimate, time base kept)
            _fR = Quaternion.Slerp(_fR, r, _unconfirmedTurnFollow);
            _fAngVel = Vector3.zero;
        }
        else _fAngVel = Vector3.zero;

        FilterFinger(0, Accept(tT), ref _fTimeT, now);
        FilterFinger(4, Accept(tI), ref _fTimeI, now);
        _fTime = now;
    }

    /// <summary>The 4 angles of one finger (starting at first) under FilterStep's accept / reject rule.</summary>
    private void FilterFinger(int first, float accept, ref float lastTime, float now)
    {
        if (accept <= 0f)
        {
            for (int k = first; k < first + 4; k++) _fVelA[k] = 0f;
            return;
        }
        float te = Mathf.Max(now - lastTime, 1e-3f);
        float ad = OneEuroAlpha(te, _speedCutoff);
        for (int k = first; k < first + 4; k++)
        {
            float x = _fit.Angles[k];
            _fSpeedA[k] = Mathf.Lerp(_fSpeedA[k], Mathf.Abs(x - _fA[k]) / te, ad);
            float newA = Mathf.Lerp(_fA[k], x, OneEuroAlpha(te, _minCutoff + _betaAngle * _fSpeedA[k]) * accept);
            _fVelA[k] = Mathf.Lerp(_fVelA[k], (newA - _fA[k]) / te, 0.5f);
            _fA[k] = newA;
        }
        lastTime = now;
    }

    /// <summary>Trust -> follow factor: below _rejectBelow = 0 (dropped), otherwise at least _acceptFloor.</summary>
    private float Accept(float trust) => trust >= _rejectBelow ? Mathf.Max(trust, _acceptFloor) : 0f;

    private static Vector3 AngularVelocity(Quaternion from, Quaternion to, float te)
    {
        (to * Quaternion.Inverse(from)).ToAngleAxis(out float dAng, out Vector3 axis);
        if (dAng > 180f) dAng -= 360f;
        return float.IsFinite(axis.x) ? axis * (dAng / te) : Vector3.zero;
    }

    /// <summary>Trust (0..1) from the mean confidence of image points [from..to] of the latest solve (Python model).
    /// Points near / outside the image edge count as 0 (_rejectEdgePoints).</summary>
    private float ConfTrust(int from, int to)
    {
        float sum = 0f;
        for (int i = from; i <= to; i++) sum += _confIn[i];
        return ConfToTrust(sum / (to - from + 1));
    }

    /// <summary>Confidence of the 3 palm points (wrist, thumb base, index base), which decide the wrist.</summary>
    private float PalmConfTrust()
    {
        float sum = 0f;
        foreach (int i in PalmPoints) sum += _confIn[i];
        return ConfToTrust(sum / PalmPoints.Length);
    }

    private float ConfToTrust(float meanConf) =>
        Mathf.Clamp01((meanConf - _confLow) / Mathf.Max(_confHigh - _confLow, 1e-4f));

    private static float OneEuroAlpha(float te, float cutoff)
    {
        float r = 2f * Mathf.PI * cutoff * te;
        return r / (r + 1f);
    }
}
