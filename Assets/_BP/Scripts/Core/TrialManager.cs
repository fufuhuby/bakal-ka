using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BP.Input;
using BP.Logging;
using BP.Secondary;
using UnityEngine;
using UnityEngine.InputSystem;

namespace BP.Core
{
    /// <summary>
    /// Definice jednoho bloku měření.
    /// </summary>
    [Serializable]
    public struct BlockDefinition
    {
        public InteractionCondition condition;
        public LoadCondition load;
        public AssemblyTemplate template;

        [Tooltip("Tréninkový blok se do analýzy nezahrnuje, ale loguje se taky.")]
        public bool isTraining;

        [Tooltip("Předloha je skrytá a odkrývá se jen na vyžádání tlačítkem. " +
                 "Manipulace patří na BLOK, ne na šablonu — šablona popisuje " +
                 "strukturu, tohle je způsob, jakým se k ní participant dostává.")]
        public bool referenceOnDemand;

        public override string ToString()
            => $"{condition}/{load}/{(template != null ? template.templateId : "?")}"
               + (isTraining ? " (trenink)" : "");
    }

    /// <summary>
    /// Výsledek jednoho odehraného bloku. Drží se v paměti po celou session,
    /// aby šla na konci ukázat souhrnná tabulka.
    ///
    /// SLOŽKY ČASU ZŮSTÁVAJÍ ODDĚLENÉ i tady. Postihy za minuté terče jsou
    /// zpětná vazba pro participanta, ne měřená veličina — kdyby se do
    /// completion time přičetly, byl by hlavní výsledek funkcí sekundární
    /// úlohy a rozdíl mezi podmínkami by se nedal interpretovat.
    /// </summary>
    public struct BlockResult
    {
        public int index;
        public InteractionCondition condition;
        public LoadCondition load;
        public string templateId;
        public bool isTraining;

        /// <summary>Řešil blok i velikosti? Odlišuje druhý blok od prvního.</summary>
        public bool usesSizes;
        public string reason;

        public float rawTime;
        public int penaltyCount;
        public float penaltyTime;

        public int stepsDone;
        public int stepsTotal;
        public int wrongObjects;
        public int rejectedPlacements;

        public bool secondaryRan;
        public int activations;
        public int hits;
        public float hitRate;
        public float meanReactionTime;

        public bool referenceOnDemand;
        public int revealCount;
        public float revealTime;
    }

    /// <summary>
    /// Výsledek celé session jednoho participanta — jeden řádek žebříčku.
    ///
    /// ŘADÍ SE PODLE CELKOVÉHO ČASU VČETNĚ POSTIHŮ, ne podle čistého.
    /// Čistý čas je měřená veličina, ale jako skóre by odměňoval toho, kdo
    /// terče ignoroval: minutý terč by ho nic nestál. Celkový čas je přesně
    /// to, co participant během bloku viděl na časomíře.
    /// </summary>
    public struct SessionScore
    {
        public string participantId;
        public string soubor;
        public string datum;

        /// <summary>Ze zkrácené verze? Starší souhrny verzi nenesou = plná.</summary>
        public bool zkracena;

        /// <summary>
        /// Hlasová, nebo klasická. Session je vždycky jen jedna podmínka —
        /// druhá se hraje zvlášť — takže se dá vzít z prvního měřeného bloku.
        /// </summary>
        public InteractionCondition condition;

        public float cleanTime;
        public float penaltyTime;
        public int penaltyCount;

        /// <summary>
        /// Kolikrát participant vytvořil objekt, který do předlohy nepatřil —
        /// špatný tvar, barva nebo velikost. Sčítá se přes měřené bloky.
        /// </summary>
        public int wrongObjects;
        public float TotalTime => cleanTime + penaltyTime;

        public int measuredBlocks;
        public bool complete;

        public int activations;
        public int hits;
        public float HitRate => activations > 0 ? (float)hits / activations : 0f;
    }

    /// <summary>
    /// Řídí celou session: pořadí bloků, counterbalancing, spouštění
    /// a zastavování obou úloh, logování a zamykání menu.
    ///
    /// COUNTERBALANCING: pořadí podmínek se mezi participanty střídá
    /// (sudá skupina začíná menu, nepálná hlasem), aby se efekt učení
    /// a únavy rozložil rovnoměrně na obě podmínky. Zároveň se rotuje
    /// přiřazení šablon, aby žádná podmínka nedostávala systematicky
    /// tu samou strukturu.
    ///
    /// V rámci podmínky jde vždy SingleTask před DualTask — baseline musí
    /// být naměřená bez zátěže, aby se z ní dal spočítat dual-task cost.
    /// Pořadí je stejné v obou podmínkách, takže se případný efekt učení
    /// mezi nimi vyruší.
    /// </summary>
    public class TrialManager : MonoBehaviour
    {
        [Header("Participant")]
        [SerializeField] private string participantId = "P01";

        [Tooltip("Skupina counterbalancingu. Sudá = menu první, nepálná = hlas první.")]
        [SerializeField] private int counterbalanceGroup;

        [Header("Bloky")]
        [Tooltip("Bloky v základním pořadí. Counterbalancing je přeskládá podle skupiny.")]
        [SerializeField] private List<BlockDefinition> blocks = new List<BlockDefinition>();

        [Tooltip("Tutoriál z hlavního menu. Běží jako blok, ale do výsledků " +
                 "ani do pořadí session nevstupuje — je to nácvik ovládání, " +
                 "ne měření.")]
        [SerializeField] private BlockDefinition tutorialBlock;

        [Tooltip("Tutoriál hlasové verze. Musí mít condition = Voice, jinak by " +
                 "se v něm ukázal inventář místo okna s příkazy.")]
        [SerializeField] private BlockDefinition voiceTutorialBlock;

        [Tooltip("Kolik terčů je v tutoriálu ve hře. Sedm najednou je pro " +
                 "první seznámení moc.")]
        [SerializeField] private int tutorialTargetCount = 3;

        [Header("Zkrácená verze")]
        [Tooltip("Předlohy, ze kterých se ve zkrácené verzi losuje pro klasické " +
                 "ovládání. Jen bez velikostí, aby byla obtížnost stejná.")]
        [SerializeField] private AssemblyTemplate[] zkracenaPredlohyMenu;

        [Tooltip("Totéž pro hlasové ovládání.")]
        [SerializeField] private AssemblyTemplate[] zkracenaPredlohyHlas;

        [Header("Úlohy")]
        [SerializeField] private AssemblyTaskController task;
        [SerializeField] private SecondaryTaskManager secondaryTask;

        [Tooltip("Časomíra bloku. Drží čistý čas a postihy odděleně.")]
        [SerializeField] private BlockTimer timer;
        [Tooltip("Stavební vodítko uprostřed — drátový model aktuálního kroku.")]
        [SerializeField] private TemplateVisualizer templateVisualizer;

        [Tooltip("Předloha vedle stavební plochy — plný barevný model celé struktury. " +
                 "Musí se přepínat spolu s vodítkem, jinak v dalším bloku zůstane " +
                 "viset struktura z bloku předchozího.")]
        [SerializeField] private TemplateVisualizer referenceVisualizer;
        [SerializeField] private ShapeSpawner spawner;

        [Header("Vstupní zdroje podmínek")]
        [SerializeField] private MenuRequestSource menuSource;

        [Tooltip("Zdroj pro hlasovou podmínku — mikrofon, Whisper, rozbor " +
                 "českého povelu.")]
        [SerializeField] private VoiceRequestSource voiceSource;

        [Tooltip("Kořen inventáře (MenuAnchor). V HLASOVÉM bloku se schová — " +
                 "kdyby zůstal, mohl by z něj participant objekt naklepat " +
                 "rukou a podmínky by se přestaly lišit v tom jediném, v čem " +
                 "se lišit mají.")]
        [SerializeField] private GameObject menuRoot;

        [Tooltip("Okno s hlasovými příkazy. Stojí na místě inventáře a nahrazuje " +
                 "jeho roli nápovědy — bez něj by si participant musel slovník " +
                 "pamatovat a rozdíl mezi podmínkami by zčásti měřil paměť.")]
        [SerializeField] private VoiceHelpPanel voiceHelp;

        [Header("Kalibrace")]
        [Tooltip("Zámek pozice menu. Během bloku se zamkne, mezi bloky odemkne.")]
        [SerializeField] private MenuDragHandle menuLock;

        [Tooltip("Totéž pro okno s hlasovými příkazy. Obě podmínky musí mít " +
                 "rozhraní během měření stejně pevně na místě.")]
        [SerializeField] private MenuDragHandle voiceHelpLock;

        [Tooltip("Zamykat menu v měřených blocích. Při MĚŘENÍ nechat zapnuté — " +
                 "posouvání během bloku mění vzdálenost ruky k menu a ta se " +
                 "propisuje do completion time. Pro zkoušení lze vypnout.")]
        [SerializeField] private bool lockMenuDuringMeasuredBlocks = true;

        [Header("Zobrazení")]
        [Tooltip("Objekty, které jsou skryté, dokud nezačne první blok — " +
                 "aby participant na úvodní obrazovce viděl jen instrukci " +
                 "a nerozptylovalo ho pracoviště.")]
        [SerializeField] private GameObject[] hiddenUntilStart = System.Array.Empty<GameObject>();

        [Header("Ovládání operátorem")]
        [Tooltip("1 = klasická session, 2 = hlasová session, N = další blok, " +
                 "K = ukončit, R = zopakovat, L = zamknout/odemknout menu, " +
                 "C = přecentrovat pracoviště, V = změřit výšku očí, " +
                 "T = rozsvítit terč, S = zapnout/vypnout sekundární úlohu.")]
        [SerializeField] private bool keyboardControl = true;

        [Tooltip("Pracoviště. Umožní ho přecentrovat před participanta klávesou C.")]
        [SerializeField] private WorkspaceLayout workspace;

        [Tooltip("Rozmístění periferních terčů. Po přecentrování se terče " +
                 "rozloží znovu — excentricita se počítá od skutečné výšky " +
                 "očí, a ta je u každého participanta jiná.")]
        [SerializeField] private SecondaryTargetLayout targetLayout;

        [Tooltip("Předloha na vyžádání. Zapíná se per blok příznakem " +
                 "referenceOnDemand.")]
        [SerializeField] private ReferenceOnDemand referenceOnDemand;

        [Tooltip("Ovládat i tlačítky na ovladačích. Nutné, když testuješ sám " +
                 "v headsetu — na klávesnici se nedosáhne. Při měření " +
                 "s participantem VYPNOUT, aby si blok nespustil sám.")]
        [SerializeField] private bool controllerControl = true;

        [Tooltip("Spustit sekundární úlohu v KAŽDÉM bloku, i v single-task. " +
                 "Jen pro zkoušení — nevyžaduje mačkání tlačítek. " +
                 "Při měření VYPNOUT, jinak zmizí baseline bez zátěže " +
                 "a nepůjde spočítat dual-task cost.")]
        [SerializeField] private bool runSecondaryInAllBlocks;

        [Tooltip("Spustit první blok hned po Play. Pro zkoušení pohodlné; " +
                 "při měření s participantem vypnout, aby blok začal až na pokyn.")]
        [SerializeField] private bool autoStartFirstBlock = true;

        /// <summary>Index aktuálního bloku v přeskládaném pořadí. -1 = session neběží.</summary>
        public int CurrentBlockIndex { get; private set; } = -1;

        public bool BlockRunning { get; private set; }

        private BlockDefinition _pripravenyBlok;
        private bool _cekaNaStart;
        public bool SessionComplete => CurrentBlockIndex >= _order.Count;

        /// <summary>
        /// Blok je nachystaný a čeká se, až participant potvrdí, že je
        /// připravený. Pracoviště i ovládání jsou vidět, předloha ne a čas
        /// neběží.
        /// </summary>
        public event Action<BlockDefinition, int> BlockReady;

        public event Action<BlockDefinition, int> BlockStarted;
        public event Action<BlockDefinition, int> BlockEnded;
        public event Action SessionEnded;

        /// <summary>Tutoriál skončil — menu se má vrátit na úvodní obrazovku.</summary>
        public event Action TutorialEnded;

        /// <summary>Běží právě tutoriál, ne měřený blok?</summary>
        public bool TutorialRunning { get; private set; }

        /// <summary>Odehrané bloky v pořadí, v jakém proběhly.</summary>
        public IReadOnlyList<BlockResult> Results => _results;

        /// <summary>Kolik bloků má session celkem — pro zobrazení postupu.</summary>
        public int BlockCount
        {
            get
            {
                if (_order.Count == 0) BuildOrder();
                return _order.Count;
            }
        }

        private readonly List<BlockDefinition> _order = new List<BlockDefinition>();
        private readonly List<BlockResult> _results = new List<BlockResult>();

        /// <summary>Logy bloků téhle session — pro odeslání do Tursa.</summary>
        private readonly List<string> _souboryBloku = new List<string>();
        private TrialLogger _logger;

        /// <summary>
        /// Otevřený log běžícího bloku, nebo null. Čte to zpětná vazba, aby
        /// si do dat zapsala, v jaké verzi ozvučení session běžela — bez toho
        /// by u starších souborů nešlo poznat, jestli měl participant zvuk.
        /// </summary>
        public TrialLogger Logger => _logger;

        // Chyby se počítají tady, ne v úloze — úloha je bez stavu mezi bloky
        // a čítač v ní by se musel resetovat zvenčí, což je snadné zapomenout.
        private int _wrongObjects;
        private int _rejectedPlacements;

        // Operátorské akce na ovladačích. A/B/X/Y nejsou použité ani k uchopení
        // (to je trigger a grip), ani k obsluze menu (to je poke a ray),
        // takže se nemohou plést do samotné úlohy.
        private InputAction _nextBlockAction;
        private InputAction _recenterAction;
        private InputAction _triggerTargetAction;
        private InputAction _toggleSecondaryAction;

        /// <summary>
        /// ID participanta, pod kterým se ukládají data. Nastavuje se
        /// z úvodní nabídky, protože zapomenuté ID je nejdražší chyba, jakou
        /// při měření můžeš udělat: data se smíchají s cizími a rozdělit
        /// zpátky už nejdou.
        /// </summary>
        public string ParticipantId => participantId;

        private const string KlicId = "BP_participantId";

        public void SetParticipantId(string value)
        {
            if (string.IsNullOrEmpty(value)) return;

            participantId = value;

            // PŘEŽIJE RESTART APLIKACE. Hodnota ze scény by se po každém
            // spuštění vrátila na P01 a měřilo by se pod cizím ID, aniž by
            // si toho kdokoli všiml.
            PlayerPrefs.SetString(KlicId, value);
            PlayerPrefs.Save();

            BuildOrder();
        }

        /// <summary>
        /// Písmeno těchto brýlí (A, B, …), nebo null. ID participanta pak
        /// začíná tímhle písmenem (B07), takže dvoje brýle nikdy nedají
        /// stejné ID.
        ///
        /// PROČ ZE SOUBORU, NE ZE SCÉNY: při testování bude víc brýlí se
        /// stejným buildem a každé si počítají ID samy od jedničky. Písmeno
        /// se proto zapisuje při instalaci (Tools/instaluj.ps1 -Bryle B) do
        /// bryle.txt vedle dat; aktualizace aplikace ho nesmaže.
        /// </summary>
        public string Bryle { get; private set; }

        public bool MaBryle => !string.IsNullOrEmpty(Bryle);

        /// <summary>Zkrácený identifikátor zařízení — pojistka, kdyby se
        /// písmeno spletlo. Jde do souhrnu i do Tursa.</summary>
        public static string Zarizeni
        {
            get
            {
                var id = SystemInfo.deviceUniqueIdentifier ?? "";
                return id.Length > 10 ? id.Substring(0, 10) : id;
            }
        }

        public const string SouborBryli = "bryle.txt";

        private void NacistBryle()
        {
            Bryle = null;
            try
            {
                var cesta = Path.Combine(Application.persistentDataPath, SouborBryli);
                if (File.Exists(cesta))
                {
                    var t = File.ReadAllText(cesta).Trim().ToUpperInvariant();
                    if (t.Length == 1 && t[0] >= 'A' && t[0] <= 'Z') Bryle = t;
                    else Debug.LogError("[TrialManager] " + SouborBryli + " má neplatný obsah: '" + t + "'");
                }
            }
            catch (Exception e)
            {
                Debug.LogError("[TrialManager] Písmeno brýlí nejde přečíst: " + e.Message);
            }

            // V editoru se zkouší bez instalace — X se v brýlích nepoužívá
            // a z editoru se do Tursa nic neposílá.
            if (Bryle == null && Application.isEditor) Bryle = "X";
        }

        private void Awake()
        {
            NacistBryle();

            var ulozene = PlayerPrefs.GetString(KlicId, "");
            if (!string.IsNullOrEmpty(ulozene)) participantId = ulozene;

            // ID MUSÍ ZAČÍNAT PÍSMENEM BRÝLÍ. Uložené P01 z doby před písmeny,
            // nebo ID z jiného písmene (brýle přeinstalované jako jiné), se
            // přepíše na první číslo tohoto písmene.
            if (MaBryle && (string.IsNullOrEmpty(participantId) || participantId[0].ToString() != Bryle))
            {
                participantId = Bryle + "01";
                PlayerPrefs.SetString(KlicId, participantId);
                PlayerPrefs.Save();
            }

            BuildOrder();
            NapojitHlas();
        }

        private void OnEnable()
        {
            if (!controllerControl) return;

            _recenterAction = Bind("BP_Recenter", "<XRController>{LeftHand}/primaryButton",
                MimoBlok(RecenterWorkspace));
            _nextBlockAction = Bind("BP_NextBlock", "<XRController>{LeftHand}/secondaryButton",
                MimoBlok(StartNextBlock));
            _triggerTargetAction = Bind("BP_Target", "<XRController>{RightHand}/primaryButton",
                MimoBlok(TriggerSecondaryTargetForTesting));
            _toggleSecondaryAction = Bind("BP_Secondary", "<XRController>{RightHand}/secondaryButton",
                MimoBlok(ToggleSecondaryTaskForTesting));
        }

        private void OnDisable()
        {
            Unbind(ref _recenterAction);
            Unbind(ref _nextBlockAction);
            Unbind(ref _triggerTargetAction);
            Unbind(ref _toggleSecondaryAction);
        }

        /// <summary>
        /// Obalí operátorskou zkratku tak, aby během bloku neudělala nic.
        ///
        /// PROČ TO MUSÍ BÝT: A/B/X/Y na ovladačích jsou zkratky pro zkoušení
        /// v headsetu — přecentrovat pracoviště, rozsvítit terč, zapnout
        /// a vypnout sekundární úlohu, další blok. Jenže během bloku má
        /// participant obě ruce v úloze a mačká je omylem.
        ///
        /// V měření 19. 9. to stálo celý blok: v čase 1:09 se tlačítkem
        /// vypnula sekundární úloha a do konce bloku, tedy další téměř dvě
        /// minuty, se nerozsvítil jediný terč. Předtím se ve stejném bloku
        /// jedenáctkrát přecentrovalo pracoviště. Takový blok se do dat
        /// počítat nedá — a přitom na něm zvenčí není nic vidět.
        ///
        /// Klávesnice zůstává beze změny: u ní sedí operátor, ne participant.
        /// </summary>
        private Action MimoBlok(Action akce)
        {
            return () =>
            {
                if (BlockRunning || _cekaNaStart)
                {
                    Debug.Log("[TrialManager] Zkratka na ovladači je během bloku vypnutá.");
                    return;
                }

                akce();
            };
        }

        private static InputAction Bind(string name, string path, Action callback)
        {
            var action = new InputAction(name, InputActionType.Button, path);
            action.performed += _ => callback();
            action.Enable();
            return action;
        }

        private static void Unbind(ref InputAction action)
        {
            if (action == null) return;
            action.Disable();
            action.Dispose();
            action = null;
        }

        private void Start()
        {
            // Postih za minutý terč. Přičítá se jen k zobrazenému času —
            // do čistého času nevstupuje.
            if (secondaryTask != null && timer != null)
                secondaryTask.TargetMissed += _ => timer.AddPenalty();

            // Na úvodní obrazovce je vidět jen instrukce.
            SetWorkspaceVisible(false);

            // Mikrofon se rozběhne hned při startu aplikace a už se nevypne.
            // Jeho rozjezd zadrhne o pár snímků a Quest na to reaguje
            // přesýpacími hodinami — tady to padne do načítání, kde si toho
            // nikdo nevšimne. Povely se přitom nepřijímají, dokud blok
            // nezačne.
            if (voiceSource != null) voiceSource.WarmUpMic();

            if (autoStartFirstBlock) StartSession();
        }

        private void OnDestroy()
        {
            if (_logger != null) _logger.Dispose();
        }

        private void Update()
        {
            if (!keyboardControl) return;

            var kb = Keyboard.current;
            if (kb == null) return;

            // Spuštění session z klávesnice. V editoru se na tlačítka v nabídce
            // bez brýlí nedá kliknout — hlasovou verzi by tam jinak nešlo
            // vyzkoušet jinak než voláním z kódu.
            if (kb.digit1Key.wasPressedThisFrame) StartSession(SessionMode.Classic);
            if (kb.digit2Key.wasPressedThisFrame) StartSession(SessionMode.Voice);

            if (kb.nKey.wasPressedThisFrame) StartNextBlock();
            if (kb.kKey.wasPressedThisFrame) EndCurrentBlock("ukonceno operatorem");
            if (kb.rKey.wasPressedThisFrame) RepeatCurrentBlock();

            // Ruční override zámku menu — pro ladění a pro případ, kdy si
            // participant potřebuje menu posunout i mimo tréninkový blok.
            if (kb.lKey.wasPressedThisFrame) ToggleMenuLock();
            if (kb.cKey.wasPressedThisFrame) RecenterWorkspace();
            if (kb.vKey.wasPressedThisFrame) PrekalibrovatVysku();

            // Zkoušení sekundární úlohy mimo dual-task blok.
            if (kb.tKey.wasPressedThisFrame) TriggerSecondaryTargetForTesting();
            if (kb.sKey.wasPressedThisFrame) ToggleSecondaryTaskForTesting();
        }

        /// <summary>
        /// Ukáže to rozhraní, které k podmínce patří, a schová to druhé.
        ///
        /// Menu a okno s příkazy se VYLUČUJÍ. Kdyby byl v hlasovém bloku vidět
        /// inventář, dal by se objekt vytvořit klepnutím a podmínka by přestala
        /// být hlasová; kdyby v klasickém bloku viselo okno s příkazy, mátlo by,
        /// protože mluvit tam nejde.
        /// </summary>
        private void PrepnoutRozhrani(BlockDefinition block)
        {
            var hlas = block.condition == InteractionCondition.Voice;

            if (menuRoot != null) menuRoot.SetActive(!hlas);

            // Vstup do menu se zamyká i tak. Skrytý objekt sice klepnout nejde,
            // ale kdyby se někdy zobrazoval z jiného důvodu, nesmí do dat
            // propustit požadavek z nesprávné podmínky.
            if (menuSource != null) menuSource.SetInputEnabled(!hlas);

            // Obě podmínky musí o velikostech vědět totéž, jinak by hlas
            // v bloku bez velikostí propustil požadavek, který menu vyrobit
            // nemůže.
            var sVelikostmi = block.template != null && block.template.usesSizes;
            if (voiceSource != null) voiceSource.SetRequiresSize(sVelikostmi);

            if (voiceHelp == null) return;

            voiceHelp.Configure(sVelikostmi, block.referenceOnDemand);
            voiceHelp.SetVisible(hlas);
        }

        /// <summary>
        /// Napojí hlasové vyžádání plánku. Dělá se to jednou, ne při každém
        /// bloku — opakované přihlašování by událost spustilo tolikrát,
        /// kolikrát blok začal, a jedno vyslovení by odkrylo plánek víckrát.
        /// </summary>
        private void NapojitHlas()
        {
            if (voiceSource == null || _hlasNapojen) return;

            voiceSource.RevealRequested += OnVoiceReveal;
            _hlasNapojen = true;
        }

        private bool _hlasNapojen;

        /// <summary>Který z tutoriálů právě běží. Terče z něj berou seed.</summary>
        private BlockDefinition _tutorialBlok;

        private void OnVoiceReveal()
        {
            if (referenceOnDemand != null) referenceOnDemand.Reveal();
        }

        // ---- Režim session ----

        /// <summary>
        /// Co se z nabídky spustilo. Klasika a hlas se měří ZVLÁŠŤ, tedy jako
        /// dvě samostatné session, ne jako dvě poloviny jedné.
        ///
        /// PROČ NE JEDNA SESSION S OBĚMA PODMÍNKAMI: dohromady by to byl
        /// víc než dvacetiminutový běh v brýlích a únava by se přičetla
        /// k druhé podmínce v pořadí. Rozdělené session se dají odehrát
        /// s pauzou a pořadí se vyváží mezi participanty tím, koho pustíš
        /// nejdřív na kterou.
        /// </summary>
        public enum SessionMode
        {
            /// <summary>Jen bloky s ovládáním přes menu.</summary>
            Classic = 0,

            /// <summary>Jen bloky s hlasovým ovládáním.</summary>
            Voice = 1,

            /// <summary>Obojí za sebou. Pro vyvážený běh, až na to dojde.</summary>
            Both = 2
        }

        [Header("Session")]
        [Tooltip("Který režim se spustí, když session začne bez výběru " +
                 "z nabídky (klávesou nebo z inspektoru).")]
        [SerializeField] private SessionMode defaultMode = SessionMode.Classic;

        /// <summary>Režim, ve kterém běží nebo naposledy běžela session.</summary>
        public SessionMode Mode { get; private set; }

        /// <summary>
        /// Zkrácená session: jen první blok podmínky, ale s dvojí úlohou.
        ///
        /// PROČ: pro uživatelské testování stačí podle vedoucího první
        /// úroveň. Měří se ale kognitivní zátěž, a ta se pozná jen na
        /// sekundární úloze — první blok bez terčů by ji neměřil vůbec.
        /// Plná verze (tlačítko HRA) zůstává se všemi bloky.
        /// </summary>
        public bool Zkracena { get; private set; }

        /// <summary>
        /// Spustí session v daném režimu od začátku. Volá nabídka.
        /// </summary>
        public void StartSession(SessionMode mode) => StartSession(mode, true);

        /// <summary>
        /// Spustí session. zkracena = jen první blok s terči (měření),
        /// jinak všechny bloky (plná verze, tlačítko HRA).
        /// </summary>
        public void StartSession(SessionMode mode, bool zkracena)
        {
            if (BlockRunning)
            {
                Debug.LogWarning("[TrialManager] Blok už běží — session se nespouští znovu.");
                return;
            }

            // BEZ PÍSMENA SE NEMĚŘÍ. Jinak by data šla pod ID, které můžou
            // mít i jiné brýle, a rozdělit by je zpětně nešlo.
            if (!MaBryle)
            {
                Debug.LogError("[TrialManager] Brýle nemají písmeno (" + SouborBryli
                               + ") — session se nespouští. Nainstaluj přes Tools/instaluj.ps1 -Bryle X.");
                return;
            }

            Mode = mode;
            Zkracena = zkracena;
            BuildOrder();

            NastavitVysku();

            // Výsledky se musí vyprázdnit, jinak by tabulka na konci mísila
            // bloky z klasické a hlasové session dohromady.
            _results.Clear();
            _souboryBloku.Clear();

            CurrentBlockIndex = -1;
            StartNextBlock();
        }

        // ---- Pořadí bloků ----

        /// <summary>
        /// Přeskládá bloky podle skupiny counterbalancingu.
        /// Zachovává pravidlo SingleTask → DualTask v rámci každé podmínky.
        /// </summary>
        public void BuildOrder()
        {
            _order.Clear();
            if (blocks.Count == 0) return;

            var menuBlocks = new List<BlockDefinition>();
            var voiceBlocks = new List<BlockDefinition>();

            foreach (var b in blocks)
            {
                if (b.condition == InteractionCondition.Menu) menuBlocks.Add(b);
                else voiceBlocks.Add(b);
            }

            SortSingleBeforeDual(menuBlocks);
            SortSingleBeforeDual(voiceBlocks);

            if (Zkracena)
            {
                menuBlocks = PrvniSTerci(menuBlocks, zkracenaPredlohyMenu);
                voiceBlocks = PrvniSTerci(voiceBlocks, zkracenaPredlohyHlas);
            }

            // Režim rozhoduje, které bloky se do pořadí vůbec dostanou.
            // Vyvažování uvnitř režimu se tím neruší — jen se netýká
            // podmínky, která v téhle session neběží.
            if (Mode == SessionMode.Classic)
            {
                _order.AddRange(menuBlocks);
                return;
            }

            if (Mode == SessionMode.Voice)
            {
                _order.AddRange(voiceBlocks);
                return;
            }

            var menuFirst = counterbalanceGroup % 2 == 0;

            if (menuFirst)
            {
                _order.AddRange(menuBlocks);
                _order.AddRange(voiceBlocks);
            }
            else
            {
                _order.AddRange(voiceBlocks);
                _order.AddRange(menuBlocks);
            }
        }

        /// <summary>
        /// Z bloků jedné podmínky nechá jen první měřený a pustí v něm terče.
        ///
        /// KOPIE, NE ÚPRAVA. Bloky jsou nastavené ve scéně a plná verze je
        /// potřebuje beze změny. Zátěž se přepíná na DualTask, aby se blok
        /// tak i jmenoval v datech (název CSV, souhrn) a terče se spustily
        /// stejnou cestou jako v plné verzi.
        /// </summary>
        /// <summary>
        /// PŘEDLOHA SE LOSUJE. Kdo zkrácenou verzi pouští opakovaně (pilot,
        /// zkoušení, dva pokusy jednoho participanta), měl pořád tutéž síť
        /// a skládal ji už zpaměti. Losuje se jen mezi předlohami bez
        /// velikostí, takže obtížnost zůstává stejná; která padla, je
        /// v hlavičce logu (template).
        /// </summary>
        private static List<BlockDefinition> PrvniSTerci(List<BlockDefinition> list,
                                                        AssemblyTemplate[] los)
        {
            var vysledek = PrvniSTerci(list);
            var kandidati = new List<AssemblyTemplate>();
            if (los != null) foreach (var t in los) if (t != null) kandidati.Add(t);

            if (vysledek.Count > 0 && kandidati.Count > 0)
            {
                // BlockDefinition je struct: upravit kopii a vrátit ji zpět.
                var b = vysledek[0];
                b.template = kandidati[UnityEngine.Random.Range(0, kandidati.Count)];
                vysledek[0] = b;
            }

            return vysledek;
        }

        private static List<BlockDefinition> PrvniSTerci(List<BlockDefinition> list)
        {
            var vysledek = new List<BlockDefinition>();

            foreach (var b in list)
            {
                if (b.isTraining) continue;

                vysledek.Add(new BlockDefinition
                {
                    condition = b.condition,
                    load = LoadCondition.DualTask,
                    template = b.template,
                    isTraining = false,
                    referenceOnDemand = b.referenceOnDemand
                });
                break;
            }

            return vysledek;
        }

        private static void SortSingleBeforeDual(List<BlockDefinition> list)
        {
            list.Sort((a, b) =>
            {
                // Trénink vždy první, pak SingleTask, pak DualTask.
                var ka = (a.isTraining ? 0 : 1) * 10 + (int)a.load;
                var kb = (b.isTraining ? 0 : 1) * 10 + (int)b.load;
                return ka.CompareTo(kb);
            });
        }

        public IReadOnlyList<BlockDefinition> Order => _order;

        // ---- Průběh ----

        /// <summary>
        /// Zobrazí nebo skryje pracoviště. Na úvodní obrazovce má být vidět
        /// jen instrukce — šablona, menu a terče by od ní odváděly pozornost
        /// a participant by začal zkoušet dřív, než si ji přečte.
        /// </summary>
        public void SetWorkspaceVisible(bool visible)
        {
            foreach (var go in hiddenUntilStart)
                if (go != null) go.SetActive(visible);
        }

        /// <summary>Okamžitě rozsvítí jeden terč. Jen pro zkoušení.</summary>
        public void TriggerSecondaryTargetForTesting()
        {
            if (secondaryTask == null)
            {
                Debug.LogWarning("[TrialManager] Není přiřazený SecondaryTaskManager.");
                return;
            }

            secondaryTask.ActivateNowForTesting();
            Debug.Log("[TrialManager] Terč aktivován (test).");
        }

        /// <summary>Zapne/vypne sekundární úlohu bez ohledu na blok. Jen pro zkoušení.</summary>
        public void ToggleSecondaryTaskForTesting()
        {
            if (secondaryTask == null) return;

            secondaryTask.ToggleForTesting(_logger);
            Debug.Log("[TrialManager] Sekundární úloha "
                      + (secondaryTask.IsRunning ? "spuštěna" : "zastavena") + " (test).");
        }

        /// <summary>
        /// Přesune pracoviště před participanta. Automatické přecentrování
        /// při startu proběhne dřív, než si participant stihne stoupnout —
        /// tohle je oprava, kterou udělá operátor, až je na místě.
        ///
        /// Během běžícího bloku se to zapíše do logu: mění se geometrie
        /// dosahu, a ta ovlivňuje completion time.
        /// </summary>
        /// <summary>
        /// Posadí pracoviště do výšky, ve které participant právě je.
        ///
        /// MĚŘÍ SE PŘI KAŽDÉM STARTU SESSION I TUTORIÁLU. Tlačítko v nabídce
        /// člověk mačká v poloze, ve které bude hrát — vsedě nebo ve stoje —
        /// takže právě tahle chvíle říká, kam plochu dát. Uvnitř session se
        /// výška už nemění; mezi bloky se pracoviště přecentrovává jen
        /// vodorovně.
        ///
        /// DŘÍV SE VÝŠKA UKLÁDALA NAPOŘÁD pod ID participanta, aby měla obě
        /// podmínky stejnou geometrii. V praxi to dopadlo tak, že po první
        /// session vsedě (oči 1,28 m, plocha 0,83 m) zůstala plocha dole
        /// i pro stojícího člověka a nešla dostat nahoru jinak než klávesou,
        /// na kterou se v brýlích nedosáhne. Stálost mezi podmínkami teď drží
        /// protokol (participant nemění polohu) a ověřuje ji log — výšku si
        /// zapisuje každý blok.
        /// </summary>
        private void NastavitVysku()
        {
            if (workspace == null) return;
            workspace.Kalibrovat();
        }

        /// <summary>
        /// Změří výšku očí znovu, hned teď. Pro operátora u klávesnice,
        /// kdyby se participant přesunul uprostřed session.
        /// </summary>
        public void PrekalibrovatVysku()
        {
            if (workspace == null)
            {
                Debug.LogWarning("[TrialManager] Není přiřazený WorkspaceLayout.");
                return;
            }

            var vyska = workspace.Kalibrovat();
            if (vyska <= 0f) return;

            // Změna geometrie uprostřed bloku mění podmínky měření. Do dat
            // to musí jít, jinak by v nich zůstal nevysvětlený skok.
            if (BlockRunning && _logger != null)
                _logger.Log(LogEvent.Note,
                    detail: "vyska prekalibrovana behem bloku: oci=" + vyska.ToString("F2") + "m");
        }

        public void RecenterWorkspace()
        {
            if (workspace == null)
            {
                Debug.LogWarning("[TrialManager] Není přiřazený WorkspaceLayout.");
                return;
            }

            workspace.RecenterToHead();

            // Terče se rozloží až po přecentrování. Kdyby zůstaly z původní
            // pozice, měl by každý jinou excentricitu, než jakou návrh
            // předpokládá — a to je právě proměnná, kterou držíme konstantní.
            if (targetLayout != null) targetLayout.Apply();

            if (BlockRunning && _logger != null)
                _logger.Log(LogEvent.Note, detail: "pracoviste precentrovano behem bloku");

            Debug.Log("[TrialManager] Pracoviště přecentrováno.");
        }

        /// <summary>
        /// Přepne zámek pozice menu. Pokud se odemkne během měřeného bloku,
        /// zapíše se to do logu — jinak by v datech zůstala nezaznamenaná
        /// změna geometrie, která ovlivňuje completion time.
        /// </summary>
        public void ToggleMenuLock()
        {
            if (menuLock == null) return;

            var newState = !menuLock.IsLocked;
            menuLock.SetLocked(newState);

            if (BlockRunning && _logger != null)
                _logger.Log(LogEvent.Note,
                    detail: "menu " + (newState ? "zamceno" : "ODEMCENO") + " behem bloku");

            Debug.Log("[TrialManager] Menu " + (newState ? "zamceno" : "odemceno"));
        }

        /// <summary>Session ve výchozím režimu — klávesa, autostart, inspektor.</summary>
        public void StartSession() => StartSession(defaultMode);

        /// <summary>
        /// Spustí tutoriál. Nemění index bloku ani seznam výsledků — po
        /// dokončení se menu vrátí na úvodní obrazovku a session může začít
        /// od začátku, jako by se nic nestalo.
        /// </summary>
        public void StartTutorial() => StartTutorial(false);

        /// <summary>
        /// Spustí tutoriál pro jednu z podmínek.
        ///
        /// OBĚ PODMÍNKY MAJÍ MÍT NÁCVIK. Kdyby ho měla jen jedna, měřil by
        /// rozdíl mezi nimi zčásti to, že do druhé jde participant studený —
        /// tedy první kontakt s nenacvičeným rozhraním, ne cenu modality.
        /// </summary>
        public void StartTutorial(bool hlasem)
        {
            if (BlockRunning)
            {
                Debug.LogWarning("[TrialManager] Nejdřív ukonči běžící blok.");
                return;
            }

            _tutorialBlok = hlasem ? voiceTutorialBlock : tutorialBlock;

            NastavitVysku();

            if (_tutorialBlok.template == null)
            {
                Debug.LogError("[TrialManager] Tutoriál nemá šablonu ("
                               + (hlasem ? "hlasový" : "klasický") + ").");
                return;
            }

            TutorialRunning = true;
            RunBlock(_tutorialBlok);

            // Terče začínají VYPNUTÉ. Když naskočí hned, participant se učí
            // vytvářet objekty a zároveň ho něco vyrušuje — obojí naráz se
            // učí špatně. Zapne je průvodce, až stavbu vysvětlí.
            if (secondaryTask != null)
            {
                secondaryTask.StopTask();
                secondaryTask.SetActiveTargetCount(0);
            }
        }

        /// <summary>
        /// Uklidí blok, který byl připravený, ale nikdy se nerozeběhl.
        ///
        /// MEZI „PŘIPRAVENÝ" A „BĚŽÍCÍ" JE DÍRA. RunBlock postaví celé
        /// pracoviště a otevře log, ale BlockRunning se zapne teprve stiskem
        /// tlačítka ZAČÍT. Kdo blok přeskočí dřív — a při zkoušení se to dělá
        /// pořád — projde kolem EndCurrentBlock, protože ta se hned na prvním
        /// řádku vrátí s tím, že žádný blok neběží.
        ///
        /// Co po takovém bloku zůstalo: pracoviště viditelné i v nabídce
        /// (stůl, inventář, terče, odkládací plocha), zapnutý hlasový vstup,
        /// log s jediným řádkem BlockStart a neodhlášení posluchači úlohy,
        /// kteří se při dalším bloku přihlásí podruhé — a chyby se pak
        /// počítají dvakrát.
        /// </summary>
        private void ZavritPripravenyBlok(string duvod)
        {
            if (!_cekaNaStart) return;

            _cekaNaStart = false;

            task.TaskCompleted -= OnTaskCompleted;
            task.WrongObjectCreated -= OnWrongObject;
            task.PlacementRejected -= OnPlacementRejected;

            if (menuSource != null) menuSource.SetInputEnabled(false);
            if (voiceSource != null) voiceSource.SetInputEnabled(false);

            if (referenceOnDemand != null) referenceOnDemand.Configure(null, false);
            if (voiceHelp != null) voiceHelp.SetVisible(false);

            if (menuLock != null) menuLock.SetLocked(false);
            if (voiceHelpLock != null) voiceHelpLock.SetLocked(false);

            if (secondaryTask != null) secondaryTask.StopTask();

            if (spawner != null) spawner.RemoveAll();
            SetWorkspaceVisible(false);

            // Log se uzavře řádně, ne jen zahodí. Soubor s jediným řádkem
            // BlockStart vypadá v datech jako spadlá aplikace; s důvodem
            // je na první pohled vidět, že blok nikdo neodehrál.
            if (_logger != null) _logger.CloseBlock(duvod);
        }

        public void StartNextBlock()
        {
            if (BlockRunning)
            {
                Debug.LogWarning("[TrialManager] Blok už běží. Nejdřív ho ukonči (K).");
                return;
            }

            // Pořadí je v neserializovaném seznamu. Rekompilace za běhu (domain
            // reload) ho vyprázdní, aniž by se znovu spustil Awake — bez tohoto
            // by session tiše skončila jako "dokončená".
            if (_order.Count == 0) BuildOrder();

            CurrentBlockIndex++;

            if (CurrentBlockIndex >= _order.Count)
            {
                ZavritPripravenyBlok("blok neodehran, session ukoncena");

                var path = WriteResultsFile();

                // Do cloudu jde jen zkrácená verze — na ní se měří.
                if (Zkracena && path != null && BP.Logging.TursoOdesilac.Instance != null)
                    BP.Logging.TursoOdesilac.Instance.ZaraditSession(path, _souboryBloku);
                Debug.Log("[TrialManager] Session dokončena." + Environment.NewLine
                          + BuildResultsTable()
                          + (path != null ? Environment.NewLine + "souhrn: " + path : ""));

                if (SessionEnded != null) SessionEnded();
                return;
            }

            RunBlock(_order[CurrentBlockIndex]);
        }

        public void RepeatCurrentBlock()
        {
            if (_order.Count == 0) BuildOrder();

            if (CurrentBlockIndex < 0 || CurrentBlockIndex >= _order.Count)
            {
                Debug.LogWarning("[TrialManager] Není co zopakovat — session nezačala.");
                return;
            }

            if (BlockRunning) EndCurrentBlock("zopakovano");
            RunBlock(_order[CurrentBlockIndex]);
        }

        private void RunBlock(BlockDefinition block)
        {
            if (block.template == null)
            {
                Debug.LogError($"[TrialManager] Blok {block} nemá šablonu.");
                return;
            }

            if (block.condition == InteractionCondition.Voice && voiceSource == null)
            {
                Debug.LogError("[TrialManager] Hlasová podmínka není implementovaná — blok přeskočen.");
                return;
            }

            // Předchozí blok mohl zůstat viset ve stavu „připravený" — třeba
            // proto, že ho někdo přeskočil dřív, než stiskl ZAČÍT.
            ZavritPripravenyBlok("blok neodehran, nahrazen dalsim");

            ClearScene();

            // Pracoviště se posadí před participanta na začátku KAŽDÉHO bloku.
            // Přecentrování po startu scény se může minout (tracking hlavy
            // ještě neběží) a participant se mezi bloky posune nebo si sedne.
            // Blok začíná stiskem START, kdy se dívá na panel před sebou —
            // to je jediný okamžik, kdy je jeho orientace spolehlivě známá.
            if (workspace != null) workspace.RecenterToHead();

            // Terče se rozloží AŽ POTOM. Excentricita se počítá od polohy
            // hlavy, takže před přecentrováním by seděla na starou pozici.
            if (targetLayout != null) targetLayout.Apply();

            // Šablona bloku — vodítko i předloha. Předloha se přepisovala
            // dřív jen v editoru, takže od druhého bloku ukazovala jinou
            // strukturu, než se měla stavět.
            // Vodítko nesmí prozradit identitu objektu v bloku, kde je plánek
            // na vyžádání — jinak by se dalo stavět bez plánku a manipulace
            // by byla prázdná. Váže se to na stejný příznak schválně: dvě
            // nezávislá nastavení by se dala nastavit rozporně.
            templateVisualizer.UseNeutralGuide = block.referenceOnDemand;

            templateVisualizer.SetTemplate(block.template);
            if (referenceVisualizer != null) referenceVisualizer.SetTemplate(block.template);

            // Log
            if (_logger != null) _logger.Dispose();
            _logger = new TrialLogger();
            _logger.OpenBlock(participantId, block.condition, block.load,
                block.template.templateId, CurrentBlockIndex);
            if (_logger.FilePath != null) _souboryBloku.Add(_logger.FilePath);

            // Vstupní zdroj podle podmínky
            var source = block.condition == InteractionCondition.Menu
                ? (IObjectRequestSource)menuSource
                : voiceSource;

            // Kolik vlastnosti blok resi, urcuje SABLONA — jeden zdroj pravdy.
            // Kdyby to bylo zvlast na bloku, mohl by nastat rozpor: menu by
            // velikost nabizelo a sablona ji neresila, nebo naopak.
            if (menuSource != null) menuSource.SetRequiresSize(block.template.usesSizes);

            // Hlas si loguje sám — přepis, doba rozpoznání i důvod odmítnutí
            // jsou věci, které o sobě nikdo jiný neví.
            if (voiceSource != null) voiceSource.SetLogger(_logger);

            task.Initialize(source, _logger);
            task.TaskCompleted += OnTaskCompleted;

            _wrongObjects = 0;
            _rejectedPlacements = 0;
            task.WrongObjectCreated += OnWrongObject;
            task.PlacementRejected += OnPlacementRejected;

            // PŘED STARTEM JE MENU ODEMČENÉ: při rozhlížení si ho participant
            // za lištu narovná, kam potřebuje. Zamyká se až stiskem ZAČÍT
            // (viz SpustitMereni), aby byla vzdálenost ruky k menu po celou
            // dobu měření konstantní. Dřív se zamykalo už tady a lišta tím
            // zmizela dřív, než ji kdo stihl uvidět.
            if (menuLock != null) menuLock.SetLocked(false);
            if (voiceHelpLock != null) voiceHelpLock.SetLocked(false);

            SetWorkspaceVisible(true);
            PrepnoutRozhrani(block);

            // AŽ POTOM, co je pracoviště vidět: zviditelnění by jinak
            // předlohu zase odkrylo a mechanika by v prvním okamžiku selhala.
            if (referenceOnDemand != null)
                referenceOnDemand.Configure(_logger, block.referenceOnDemand,
                    block.condition == InteractionCondition.Voice);

            // PŘEDLOHA JE JEN V BLOKU S PLÁNKEM NA VYŽÁDÁNÍ.
            //
            // V ostatních blocích je vodítko uprostřed stavby barevné —
            // ukazuje tvar i barvu kroku, který je na řadě — takže předloha
            // vedle neříkala nic navíc. Dva zdroje téže informace navíc
            // zvou k plánování dopředu, a to každý dělá jinak dlouho.
            //
            // Ve třetím bloku je vodítko naopak neutrální: prozradí kam, ne
            // co. Tam je předloha jediným zdrojem a o to jde — musí se o ni
            // říct a počítá se, kolikrát.
            if (referenceVisualizer != null && !block.referenceOnDemand)
                referenceVisualizer.gameObject.SetActive(false);

            _pripravenyBlok = block;

            // V TUTORIÁLU SE NEČEKÁ. Nácvik nic neměří a další obrazovka
            // navíc by ho jen prodloužila.
            if (TutorialRunning)
            {
                SpustitMereni();
                return;
            }

            // Předloha se schová, dokud participant nepotvrdí, že je
            // připravený. Kdyby na ni koukal už během rozhlížení, prohlédl by
            // si stavbu dopředu — a o ten kus by si zkrátil měřený čas.
            // Každý jinak, takže by to nešlo ani odečíst.
            SchovatPredlohu(true);

            // BĚHEM ČEKÁNÍ SE NEDÁ NIC VYTVOŘIT. Jinak si člověk stihne
            // nachystat první objekty dřív, než se začne měřit — a měřená
            // úloha pak začíná rozdělaná. Hýbat inventářem smí dál, to je
            // příprava pracoviště, ne řešení úlohy.
            if (menuSource != null) menuSource.SetAllowedParts(MenuPart.None);
            if (voiceSource != null) voiceSource.SetAllowedParts(MenuPart.None);

            // Výběr z předchozího bloku nebo z tutoriálu se zahodí. Jinak
            // začíná blok s už zvýrazněnou barvou a tvarem.
            if (menuSource != null) menuSource.ClearSelection();

            // Plánek se nedá odkrýt dřív, než se začne měřit. Jinak by si ho
            // šlo prohlédnout zadarmo — a počet odkrytí, který je v tomhle
            // bloku měřenou veličinou, by přestal odpovídat skutečnosti.
            if (referenceOnDemand != null) referenceOnDemand.SetBlocked(true);

            // MIKROFON SE ROZTÁČÍ UŽ TEĎ, ne až se startem měření.
            // Microphone.Start zabere na Questu znatelnou chvíli; když to
            // padlo na okamžik spuštění bloku, aplikace zadrhla a systém
            // ukázal přesýpací hodiny. Tady je na to čas — povely jsou
            // stejně zamčené, takže mikrofon jen běží naprázdno.
            if (block.condition == InteractionCondition.Voice && voiceSource != null)
                voiceSource.SetInputEnabled(true);

            _cekaNaStart = true;
            Debug.Log($"[TrialManager] Blok {CurrentBlockIndex + 1}/{_order.Count} připraven: {block}");
            if (BlockReady != null) BlockReady(block, CurrentBlockIndex);
        }

        /// <summary>
        /// Participant potvrdil, že je připravený. Teprve teď se odkryje
        /// předloha a začne se měřit.
        ///
        /// PROČ TO NEZAČÍNÁ STISKEM V NABÍDCE: prvních pár vteřin bloku by
        /// jinak měřilo rozhlížení po místnosti, ne interakci. A protože
        /// orientace s každým blokem klesá, sečetlo by se to v datech
        /// s tím, čím se bloky skutečně liší.
        /// </summary>
        public void StartReadyBlock()
        {
            if (!_cekaNaStart) return;
            _cekaNaStart = false;
            SpustitMereni();
        }

        /// <summary>Čeká se na potvrzení připravenosti?</summary>
        public bool WaitingForStart => _cekaNaStart;

        private void SpustitMereni()
        {
            var block = _pripravenyBlok;

            var zamknout = lockMenuDuringMeasuredBlocks && !block.isTraining;
            if (menuLock != null) menuLock.SetLocked(zamknout);
            if (voiceHelpLock != null) voiceHelpLock.SetLocked(zamknout);

            SchovatPredlohu(false);

            if (menuSource != null) menuSource.SetAllowedParts(MenuPart.All);
            if (voiceSource != null) voiceSource.SetAllowedParts(MenuPart.All);
            if (referenceOnDemand != null) referenceOnDemand.SetBlocked(false);

            // Terče se rozbíhají spolu s časem. Kdyby běžely už během
            // rozhlížení, minul by jich participant několik dřív, než se
            // vůbec začalo měřit.
            var runSecondary = block.load == LoadCondition.DualTask || runSecondaryInAllBlocks;
            if (runSecondary && secondaryTask != null)
            {
                // Po tutoriálu zůstával ve hře jen jeho výběr tří spodních
                // terčů — měřený blok pak střídal dva tři terče pořád dokola.
                secondaryTask.SetActiveTargetCount(-1);

                // Ve zkrácené verzi náhodné pořadí při každém spuštění.
                // Pevný seed z ID participanta dával stejnou sekvenci,
                // kdykoli se verze pustila znovu. Seed jde do logu, takže
                // sekvenci lze zpětně zopakovat.
                var seed = Zkracena ? System.Environment.TickCount : ComputeSeed(block);
                if (Zkracena && _logger != null) _logger.Log(LogEvent.Note, detail: "terce_seed=" + seed);
                secondaryTask.StartTask(_logger, seed);

                if (runSecondaryInAllBlocks && block.load != LoadCondition.DualTask)
                    _logger.Log(LogEvent.Note,
                        detail: "POZOR: sekundarni uloha bezi i v single-task bloku (vyvojove nastaveni)");
            }

            // Zkrácená a plná verze mají stejné názvy bloků; rozlišit je
            // jde jen podle téhle poznámky.
            if (_logger != null)
                _logger.Log(LogEvent.Note, detail: "verze=" + (Zkracena ? "zkracena" : "plna"));

            // GEOMETRIE PATŘÍ DO DAT. Výška plochy vůči očím určuje, jak
            // daleko se sahá, a propisuje se do completion time — bez
            // záznamu by nešlo poznat, že dva bloky měřily za jiných
            // podmínek.
            if (_logger != null && workspace != null && workspace.MaKalibraci)
                _logger.Log(LogEvent.Note,
                    detail: "oci=" + workspace.VyskaOci.ToString("F2") + "m stavba="
                            + (templateVisualizer != null
                                ? templateVisualizer.transform.position.y.ToString("F2")
                                : "?") + "m");

            if (timer != null) timer.StartBlock();

            task.StartTask();
            BlockRunning = true;

            Debug.Log($"[TrialManager] Blok {CurrentBlockIndex + 1}/{_order.Count}: {block}");
            if (BlockStarted != null) BlockStarted(block, CurrentBlockIndex);
        }

        /// <summary>
        /// Schová nebo vrátí předlohu i stavební vodítko. Během čekání na
        /// start má participant vidět pracoviště a ovládání, ne úlohu.
        /// </summary>
        /// <summary>
        /// Schová nebo vrátí stavební vodítko. Předloha zůstává schovaná vždy.
        ///
        /// PŘEDLOHA SE UŽ NIKDE NEZAPÍNÁ SAMA. V blocích i v tutoriálu je
        /// vodítko barevné, takže by neříkala nic navíc; v bloku s plánkem na
        /// vyžádání ji rozsvítí teprve ReferenceOnDemand, když si o ni někdo
        /// řekne. Kdyby ji tahle metoda po startu zapnula, plánek by se ve
        /// třetím bloku ukázal sám od sebe.
        /// </summary>
        private void SchovatPredlohu(bool schovat)
        {
            if (templateVisualizer != null)
                templateVisualizer.gameObject.SetActive(!schovat);

            if (referenceVisualizer != null)
                referenceVisualizer.gameObject.SetActive(false);
        }

        private void OnTaskCompleted()
        {
            // V tutoriálu dostavěním nic nekončí — po stavbě ještě přijde
            // vysvětlení terčů. O ukončení rozhoduje průvodce.
            if (TutorialRunning) return;

            EndCurrentBlock("uloha dokoncena");
        }

        /// <summary>
        /// Zapne terče uprostřed tutoriálu. Do té doby jsou vypnuté, aby
        /// participanta nerozptylovaly, dokud se učí vytvářet objekty.
        /// </summary>
        public void EnableTutorialTargets()
        {
            if (secondaryTask == null) return;

            secondaryTask.StartTask(_logger, ComputeSeed(_tutorialBlok));

            // Spodní terče, aby se nepřekrývaly s boxíkem instrukce.
            secondaryTask.SetActiveTargetsLowest(tutorialTargetCount);
        }

        /// <summary>Ukončí tutoriál. Volá průvodce, až projde všechny fáze.</summary>
        public void FinishTutorial()
        {
            if (!TutorialRunning) return;
            EndCurrentBlock("tutorial dokoncen");
        }

        private void OnWrongObject(ShapeInstance instance) => _wrongObjects++;

        private void OnPlacementRejected(ShapeInstance instance, float error) => _rejectedPlacements++;

        public void EndCurrentBlock(string reason)
        {
            if (!BlockRunning) return;

            BlockRunning = false;
            task.TaskCompleted -= OnTaskCompleted;
            task.WrongObjectCreated -= OnWrongObject;
            task.PlacementRejected -= OnPlacementRejected;

            // Kroky se čtou PŘED StopTask() — ta stav úlohy resetuje a
            // z dokončeného bloku by pak zbylo 0/8.
            var stepsDone = task.CurrentStep;
            var stepsTotal = task.StepCount;

            task.StopTask();

            var summary = reason;

            // Čistý čas a postihy jdou do logu ODDĚLENĚ. Completion time je
            // hlavní závislá proměnná — kdyby v něm byly postihy schované,
            // nešlo by rozlišit pomalejší stavbu od většího počtu minutí.
            if (timer != null)
            {
                timer.StopBlock();
                summary += " | " + timer.GetSummary();
            }

            var secondaryRan = secondaryTask != null && secondaryTask.IsRunning;
            if (secondaryRan)
                summary += " | " + secondaryTask.GetSummary();

            // StopTask se volá BEZ OHLEDU na to, jestli úloha běžela. Terč
            // rozsvícený mimo blok (testovací klávesou) by jinak zůstal
            // svítit, a po skrytí pracoviště se jeho časový limit zastaví —
            // zůstal by rozsvícený natrvalo a zablokoval by další aktivace.
            if (secondaryTask != null) secondaryTask.StopTask();

            var odkryti = 0;
            var odkrytiCas = 0f;
            if (referenceOnDemand != null && referenceOnDemand.IsActive)
            {
                summary += " | " + referenceOnDemand.GetSummary();
                odkryti = referenceOnDemand.RevealCount;
                odkrytiCas = referenceOnDemand.TotalRevealTime;
            }

            // Vypnout vzdy: tlacitko nema co delat v bloku, ktery mechaniku
            // neresi, a predloha se musi vratit do bezneho rezimu.
            if (referenceOnDemand != null) referenceOnDemand.Configure(null, false);
            if (voiceHelp != null) voiceHelp.SetVisible(false);

            if (_logger != null) _logger.CloseBlock(summary);

            // Mezi bloky se menu odemkne, aby si ho participant mohl narovnat.
            if (menuLock != null) menuLock.SetLocked(false);
            if (voiceHelpLock != null) voiceHelpLock.SetLocked(false);

            var block = CurrentBlockIndex >= 0 && CurrentBlockIndex < _order.Count
                ? _order[CurrentBlockIndex]
                : default(BlockDefinition);

            // Během bloku je vidět pracoviště, mimo blok jen panel.
            // Kdyby zůstalo pracoviště za shrnutím, čte se špatně obojí.
            //
            // Postavená struktura se musí UKLIDIT, ne jen schovat: objekty
            // vznikají za běhu, takže je nemá co zhasnout — v seznamu
            // schovávaných je jen jejich kontejner a ten sám o sobě zůstane
            // plný. Bez tohohle zůstala stavba viset za tabulkou výsledků.
            if (spawner != null) spawner.RemoveAll();
            SetWorkspaceVisible(false);

            if (TutorialRunning)
            {
                // Tutoriál se do výsledků nezapisuje a index bloku nechává být.
                // Terče se vrátí na plný počet, jinak by si omezení odnesl
                // do prvního měřeného bloku.
                TutorialRunning = false;
                if (secondaryTask != null) secondaryTask.SetActiveTargetCount(-1);

                Debug.Log("[TrialManager] Tutoriál ukončen: " + summary);
                if (TutorialEnded != null) TutorialEnded();
                return;
            }

            _results.Add(new BlockResult
            {
                index = CurrentBlockIndex,
                condition = block.condition,
                load = block.load,
                templateId = block.template != null ? block.template.templateId : "?",
                isTraining = block.isTraining,
                usesSizes = block.template != null && block.template.usesSizes,
                reason = reason,

                rawTime = timer != null ? timer.RawTime : 0f,
                penaltyCount = timer != null ? timer.PenaltyCount : 0,
                penaltyTime = timer != null ? timer.PenaltyTime : 0f,

                stepsDone = stepsDone,
                stepsTotal = stepsTotal,
                wrongObjects = _wrongObjects,
                rejectedPlacements = _rejectedPlacements,

                secondaryRan = secondaryRan,
                activations = secondaryTask != null ? secondaryTask.Activations : 0,
                hits = secondaryTask != null ? secondaryTask.Hits : 0,
                hitRate = secondaryTask != null ? secondaryTask.HitRate : 0f,
                meanReactionTime = secondaryTask != null ? secondaryTask.MeanReactionTime : 0f,

                referenceOnDemand = block.referenceOnDemand,
                revealCount = odkryti,
                revealTime = odkrytiCas
            });

            Debug.Log($"[TrialManager] Blok ukončen: {summary}");
            if (BlockEnded != null) BlockEnded(block, CurrentBlockIndex);
        }

        /// <summary>
        /// Seed sekvence terčů. Závisí na participantovi, úrovni zátěže
        /// a pořadí bloku v session — NE na podmínce. Stejný participant
        /// tak dostane v menu i v hlasové podmínce identické pořadí terčů,
        /// ale dva bloky jedné session se od sebe liší.
        ///
        /// POŘADÍ BLOKU TU MUSÍ BÝT. Bez něj se seed skládal jen z ID
        /// a zátěže, takže dva bloky se stejnou zátěží dostaly tutéž
        /// sekvenci — terče se rozsvěcovaly ve stejném pořadí na stejných
        /// místech. Participant si to po prvním bloku pamatuje a ve druhém
        /// už ví, kde čekat; sekundární úloha tím přestává měřit zbytkovou
        /// kapacitu a začíná měřit paměť na pořadí.
        ///
        /// PODMÍNKA SE DO SEEDU NESMÍ DOSTAT ANI OKLIKOU. Pořadí bloků uvnitř
        /// podmínky staví stejná BuildOrder ze stejné skupiny counterbalancingu,
        /// takže blok na i-té pozici klasické session odpovídá i-tému bloku
        /// hlasové — index je tedy symetrický, jméno šablony by nebylo.
        /// </summary>
        private int ComputeSeed(BlockDefinition block)
        {
            unchecked
            {
                var h = participantId != null ? participantId.GetHashCode() : 0;
                return h * 31 + (int)block.load * 7 + Mathf.Max(0, CurrentBlockIndex);
            }
        }

        private void ClearScene()
        {
            if (spawner != null) spawner.RemoveAll();
            if (secondaryTask != null) secondaryTask.StopTask();
        }

        /// <summary>Cesta k logu aktuálního bloku — pro kontrolu, že se data píšou.</summary>
        public string CurrentLogPath => _logger != null ? _logger.FilePath : null;

        /// <summary>Cesta k souhrnnému souboru poslední session, nebo null.</summary>
        public string ResultsPath { get; private set; }

        // ---- Souhrn session ----

        /// <summary>
        /// Tabulka výsledků pro zobrazení v headsetu. Sloupce se zarovnávají
        /// mezerami a text se sází neproporcionálně (TMP tag mspace) — jinak
        /// se sloupce rozjedou a tabulka přestane být čitelná.
        /// </summary>
        public string BuildResultsTable()
        {
            // TRÉNINK SE NEVYPISUJE. Do analýzy nejde a v tabulce jen mate:
            // jeho čas je vždycky nejhorší, protože se člověk teprve učí,
            // a participant si ho pak porovnává s měřenými bloky, jako by
            // patřily k sobě. Do logu se samozřejmě zapisuje dál.
            // JEDEN ŘÁDEK NA BLOK, a to POSLEDNÍ pokus.
            //
            // Opakovaný nebo vývojářsky přeskočený blok přidá do výsledků
            // další záznam, takže tabulka ukázala čtyři bloky, z toho dva
            // s plánkem. Do logu patří všechny pokusy, do shrnutí ten, který
            // nakonec platí.
            var posledni = new Dictionary<int, BlockResult>();
            foreach (var r in _results)
            {
                if (r.isTraining) continue;
                posledni[r.index] = r;
            }

            var merene = new List<BlockResult>(posledni.Values);
            merene.Sort((a, b) => a.index.CompareTo(b.index));

            if (merene.Count == 0) return "Žádné odehrané bloky.";

            var sb = new StringBuilder();

            // PODMÍNKA NENÍ SLOUPEC, ALE NADPIS. Klasika a hlas jsou dvě
            // samostatné session, takže by ve všech řádcích stálo totéž.
            // Sloupec navíc místo toho nese, ČÍM SE BLOKY LIŠÍ — bez toho
            // vypadá první řádek nevysvětlitelně nejlepší, přestože v něm
            // participant jenom stavěl a nic ho nerušilo.
            // DVA ČASY VEDLE SEBE. „Čistý" je doba stavby, „s postihy" k ní
            // přičítá pět vteřin za každý minutý terč — tedy to, co
            // participantovi běželo na časomíře. Vedle sebe je z nich hned
            // vidět, kolik ho stálo rozdělení pozornosti; samotný součet by
            // to schoval a samotný čistý čas by to zamlčel.
            sb.Append(Pad("Blok", 7)).Append(Pad("Úloha", 21))
              .Append(Pad("Čistý čas", 12)).Append(Pad("S postihy", 12))
              .Append(Pad("Chyby", 8)).Append(Pad("Terče", 9)).Append(Pad("Reakce", 10))
              .Append("Plánek")
              .AppendLine();

            sb.AppendLine(new string('-', 84));

            // Bloky se čísluji od jedné v rámci tabulky, ne podle pořadí
            // v session — po vynechání tréninku by jinak začínala dvojkou.
            for (var i = 0; i < merene.Count; i++)
            {
                var r = merene[i];

                // ČÍM SE BLOK LIŠÍ OD PŘEDCHOZÍHO. První je holá stavba,
                // druhý k ní přidává velikosti, třetí skrytý plánek. Bez toho
                // vypadá první řádek nevysvětlitelně nejlepší, přestože v něm
                // participant dělal ze všech bloků nejmíň.
                var uloha = r.condition == InteractionCondition.Menu ? "klasická" : "hlasová";
                if (r.usesSizes) uloha += " + velikost";
                else if (r.referenceOnDemand) uloha += " + plánek";

                sb.Append(Pad((i + 1).ToString(), 7))
                  .Append(Pad(uloha, 21))
                  .Append(Pad(BlockTimer.Format(r.rawTime), 12))
                  .Append(Pad(BlockTimer.Format(r.rawTime + r.penaltyTime), 12))
                  .Append(Pad(r.wrongObjects.ToString(), 8))
                  .Append(Pad(r.secondaryRan ? r.hits + "/" + r.activations : "—", 9))
                  .Append(Pad(r.secondaryRan && r.hits > 0
                      ? r.meanReactionTime.ToString("F2") + " s" : "—", 10))
                  .Append(r.referenceOnDemand ? r.revealCount + "×" : "—")
                  .AppendLine();
            }

            return sb.ToString();
        }

        // ---- Zebricek napric ulozenymi session ----

        /// <summary>
        /// Přečte souhrnné soubory všech dřívějších session. Čte se z disku,
        /// ne z paměti — jinak by přehled existoval jen do zavření aplikace
        /// a po restartu headsetu by byl prázdný.
        ///
        /// NIC SE NESLUČUJE ANI NEFILTRUJE. Řazení i výběr si dělá obrazovka,
        /// která to zobrazuje; tady jde jen o to, co je na disku.
        /// </summary>
        public List<SessionScore> ReadAllSessions()
        {
            var vysledek = new List<SessionScore>();

            try
            {
                var dir = Path.Combine(Application.persistentDataPath, "BP_Data");
                if (!Directory.Exists(dir)) return vysledek;

                foreach (var soubor in Directory.GetFiles(dir, "*_souhrn_*.csv"))
                {
                    var skore = ParseSummary(soubor);

                    // JEN ZKRÁCENÁ VERZE. Na ní se měří; plná hra (HRA)
                    // má jiný počet bloků, takže by se s ní časy nedaly
                    // porovnat a v přehledu by jen mátla.
                    if (skore.measuredBlocks > 0 && skore.zkracena) vysledek.Add(skore);
                }
            }
            catch (Exception e)
            {
                Debug.LogError("[TrialManager] Výsledky se nepodařilo načíst: " + e.Message);
            }

            return vysledek;
        }

        private static SessionScore ParseSummary(string cesta)
        {
            var s = new SessionScore { soubor = Path.GetFileName(cesta), complete = true };

            foreach (var radek in File.ReadAllLines(cesta))
            {
                if (radek.Length == 0) continue;

                if (radek[0] == '#')
                {
                    var c = radek.Split(';');
                    if (c.Length >= 2 && c[0].Contains("participant")) s.participantId = c[1].Trim();
                    else if (c.Length >= 2 && c[0].Contains("ukonceno")) s.datum = c[1].Trim();
                    else if (c.Length >= 2 && c[0].Contains("verze")) s.zkracena = c[1].Trim() == "zkracena";
                    continue;
                }

                var p = radek.Split(';');
                if (p.Length < 17 || p[0] == "blok") continue;   // hlavicka
                if (p[1] == "1") continue;                        // trenink se nepocita

                // Podminka z prvniho mereneho bloku. Dal uz se nemeni —
                // hlasova a klasicka verze jsou dve oddelene session.
                if (s.measuredBlocks == 0)
                    s.condition = p[2] == "Voice"
                        ? InteractionCondition.Voice : InteractionCondition.Menu;

                s.cleanTime += Cislo(p[5]);
                s.penaltyCount += (int)Cislo(p[6]);
                s.penaltyTime += Cislo(p[7]);
                s.wrongObjects += (int)Cislo(p[10]);
                s.activations += (int)Cislo(p[13]);
                s.hits += (int)Cislo(p[14]);
                s.measuredBlocks++;

                // Nedokoncena stavba by dala kratky cas a vyhrala by neopravnene.
                if ((int)Cislo(p[8]) < (int)Cislo(p[9])) s.complete = false;
            }

            return s;
        }

        private static float Cislo(string text)
        {
            float v;
            return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0f;
        }

        private static string Pad(string value, int width)
        {
            if (value == null) value = "";
            return value.Length >= width ? value + " " : value.PadRight(width);
        }

        /// <summary>
        /// Uloží souhrn session vedle blokových logů. Blokové logy jsou
        /// událostní a pro rychlý pohled nepoužitelné; tenhle soubor má jeden
        /// řádek na blok, takže se dá rovnou otevřít v tabulkovém procesoru.
        /// </summary>
        public string WriteResultsFile()
        {
            if (_results.Count == 0) return null;

            try
            {
                var dir = Path.Combine(Application.persistentDataPath, "BP_Data");
                Directory.CreateDirectory(dir);

                var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                var path = Path.Combine(dir, participantId + "_souhrn_" + stamp + ".csv");

                var sb = new StringBuilder();
                sb.AppendLine("# participant;" + participantId);
                sb.AppendLine("# skupina;" + counterbalanceGroup);
                sb.AppendLine("# verze;" + (Zkracena ? "zkracena" : "plna"));
                sb.AppendLine("# bryle;" + (Bryle ?? ""));
                sb.AppendLine("# zarizeni;" + Zarizeni);
                sb.AppendLine("# ukonceno;" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture));

                sb.AppendLine(string.Join(";",
                    "blok", "trenink", "podminka", "zatez", "sablona",
                    "cisty_cas_s", "postihu", "postih_s",
                    "kroku_hotovo", "kroku_celkem", "spatnych_objektu", "odmitnutych_pokladek",
                    "sekundarni_bezela", "aktivaci", "zasahu", "hit_rate", "prum_rt_s",
                    "predloha_na_vyzadani", "odkryti", "odkryti_s",
                    "ukonceni"));

                foreach (var r in _results)
                {
                    sb.AppendLine(string.Join(";",
                        (r.index + 1).ToString(CultureInfo.InvariantCulture),
                        r.isTraining ? "1" : "0",
                        r.condition.ToString(),
                        r.load.ToString(),
                        r.templateId,
                        r.rawTime.ToString("F3", CultureInfo.InvariantCulture),
                        r.penaltyCount.ToString(CultureInfo.InvariantCulture),
                        r.penaltyTime.ToString("F1", CultureInfo.InvariantCulture),
                        r.stepsDone.ToString(CultureInfo.InvariantCulture),
                        r.stepsTotal.ToString(CultureInfo.InvariantCulture),
                        r.wrongObjects.ToString(CultureInfo.InvariantCulture),
                        r.rejectedPlacements.ToString(CultureInfo.InvariantCulture),
                        r.secondaryRan ? "1" : "0",
                        r.activations.ToString(CultureInfo.InvariantCulture),
                        r.hits.ToString(CultureInfo.InvariantCulture),
                        r.hitRate.ToString("F3", CultureInfo.InvariantCulture),
                        r.meanReactionTime.ToString("F3", CultureInfo.InvariantCulture),
                        r.referenceOnDemand ? "1" : "0",
                        r.revealCount.ToString(CultureInfo.InvariantCulture),
                        r.revealTime.ToString("F1", CultureInfo.InvariantCulture),
                        r.reason));
                }

                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
                ResultsPath = path;
                return path;
            }
            catch (Exception e)
            {
                // Zápis souhrnu nesmí shodit konec session — blokové logy
                // jsou na disku už tak jako tak.
                Debug.LogError("[TrialManager] Souhrn se nepodařilo uložit: " + e.Message);
                return null;
            }
        }
    }
}
