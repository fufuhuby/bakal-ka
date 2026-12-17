using System.Collections;
using UnityEngine;
using UnityEngine.XR;

namespace BP.Core
{
    /// <summary>
    /// Drží celé pracoviště (stůl, šablonu, staging point, menu i periferní
    /// terče) jako jeden celek a umí ho přecentrovat před aktuální pozici hlavy.
    ///
    /// PROČ TO NENÍ JEN „POSUNOUT O KOUSEK": v MR je participant fyzicky tam,
    /// kde stojí v reálné místnosti, a virtuální stůl je na pevné pozici ve
    /// scéně. Každý participant si stoupne jinak a bude jinak vysoký. Bez
    /// přecentrování by jeden dosahoval pohodlně a druhý se natahoval — a
    /// délka dosahu se propisuje přímo do completion time, tedy do měřené
    /// veličiny.
    ///
    /// VÝŠKA SE ODVOZUJE OD OČÍ, ne od podlahy. Dřív seděla stavební plocha
    /// pevně 1,17 m nad podlahou, což ve stoje vycházelo pohodlně (48 cm pod
    /// očima), ale vsedě skončila přesně v úrovni očí a sahalo se na ni
    /// nahoru. Periferní terče se přitom od začátku rozmisťují od hlavy,
    /// takže se obojí rozcházelo.
    ///
    /// Výška vůči očím přitom není kosmetika: určuje, jak daleko se sahá
    /// a kolik pohybu hlavou se udělá, a propisuje se tím do completion
    /// time. Proto se měří JEDNOU za session a drží se po celou dobu —
    /// kdyby se přeměřovala při každém bloku, stačilo by si mezi bloky
    /// sednout a geometrie měření by se změnila uprostřed.
    /// </summary>
    public class WorkspaceLayout : MonoBehaviour
    {
        [Tooltip("Hlava participanta. Obvykle Main Camera z XR Origin.")]
        [SerializeField] private Transform head;

        [Tooltip("Jak daleko před hlavou má být přední hrana pracoviště (metry). " +
                 "0.10 = deska začíná 10 cm před participantem.")]
        [SerializeField] private float forwardDistance = 0.10f;

        [Tooltip("Srovnat pracoviště podle směru pohledu. Vypnuto = zachová se " +
                 "původní orientace a mění se jen pozice.")]
        [SerializeField] private bool matchHeadYaw = true;

        [Tooltip("Brát směr pracoviště z pohledu hlavy. VYPNUTO = pevný směr " +
                 "„dopředu“ prostoru brýlí; srovnává se dlouhým stiskem tlačítka " +
                 "Meta na pravém ovladači.")]
        [SerializeField] private bool smerPodlePohledu = false;

        [Tooltip("Přecentrovat automaticky po startu. Pro měření vypnout — " +
                 "operátor to udělá až když participant stojí, jak má.")]
        [SerializeField] private bool recenterOnStart = true;

        [Tooltip("Jak dlouho se čeká na platnou polohu hlavy, než se " +
                 "přecentruje naslepo (sekundy).")]
        [SerializeField] private float trackingTimeout = 5f;

        [Header("Výška")]
        [Tooltip("Jak hluboko pod očima má ležet stavební plocha (metry).\n\n" +
                 "0,30 = síť asi 25° a inventář 22° pod obzorem, tedy uprostřed " +
                 "pásma 15–30°, kam se na pracovní plochu dívá pohodlně. " +
                 "Při 0,45 seděla síť na 35° — spíš pohled do klína než na " +
                 "to hlavní, co má být vidět.\n\n" +
                 "Výš to nejde bez následků: terče se drží kolem osy " +
                 "pohledu na síť a s ní se zvedají nad obzor.")]
        [SerializeField] private float odstupPodOcima = 0.30f;

        [Tooltip("Podle čeho se odstup počítá — obvykle BuildAnchor. " +
                 "Bez něj se bere počátek pracoviště, což je u podlahy " +
                 "a odstup by pak neznamenal to, co říká.")]
        [SerializeField] private Transform vyskovaReference;

        private Vector3 _originalPosition;
        private Quaternion _originalRotation;

        private float _vyskaOci;
        private bool _maKalibraci;

        /// <summary>Naměřená výška očí, nebo 0, když se ještě neměřila.</summary>
        public float VyskaOci => _vyskaOci;

        /// <summary>Byla výška změřena?</summary>
        public bool MaKalibraci => _maKalibraci;

        private void Awake()
        {
            _originalPosition = transform.position;
            _originalRotation = transform.rotation;

            if (head == null && Camera.main != null) head = Camera.main.transform;
        }

        private void Start()
        {
            if (recenterOnStart) StartCoroutine(RecenterWhenHeadIsTracked());
        }

        /// <summary>
        /// Počká, než headset začne hlásit platnou polohu hlavy, a teprve pak
        /// přecentruje.
        ///
        /// PROČ TO NEJDE HNED VE START(): v okamžiku, kdy se scéna spustí,
        /// ještě XR obvykle nedodává polohu hlavy — kamera sedí v počátku nebo
        /// drží pozici z předchozího snímku. Přecentrování podle takové polohy
        /// posadí celé pracoviště mimo participanta a projeví se to nahodile:
        /// když se tracking náhodou stihne, je to dobře, jinak ne.
        /// </summary>
        private IEnumerator RecenterWhenHeadIsTracked()
        {
            var konec = Time.realtimeSinceStartup + trackingTimeout;

            while (Time.realtimeSinceStartup < konec)
            {
                if (IsHeadTracked())
                {
                    // Jeden snímek navíc: první platná poloha bývá ještě
                    // nedotažená, než se ustálí filtrování.
                    yield return null;
                    RecenterToHead();
                    yield break;
                }
                yield return null;
            }

            // Bez headsetu (editor, testy) se přecentruje podle toho, co je —
            // lepší než nechat pracoviště na náhodném místě ze scény.
            Debug.LogWarning("[WorkspaceLayout] Poloha hlavy se do " + trackingTimeout
                             + " s nepřihlásila — přecentrováno podle současné kamery.", this);
            RecenterToHead();
        }

        private static bool IsHeadTracked()
        {
            var hlava = InputDevices.GetDeviceAtXRNode(XRNode.CenterEye);
            if (!hlava.isValid) return false;

            bool sledovana;
            if (!hlava.TryGetFeatureValue(CommonUsages.isTracked, out sledovana)) return false;

            return sledovana;
        }

        /// <summary>
        /// Přesune pracoviště tak, aby jeho počátek ležel forwardDistance
        /// před hlavou, na stejné výšce jako doteď.
        /// </summary>
        [ContextMenu("Přecentrovat na hlavu")]
        public void RecenterToHead()
        {
            if (head == null)
            {
                Debug.LogWarning("[WorkspaceLayout] Není nastavená hlava — přecentrování přeskočeno.", this);
                return;
            }

            // SMĚR SE NEBERE Z POHLEDU. Přecentrovává se na začátku každého
            // bloku, a kdo se v tu chvíli zrovna díval bokem, dostal stůl,
            // šablonu i terče natočené bokem. Pevný směr je „dopředu“
            // prostoru brýlí (rodič kamery); když nesedí, srovná se dlouhým
            // stiskem tlačítka Meta — to otočí právě tenhle prostor.
            //
            // Vodorovně: když se participant dívá dolů na stůl, nesmí to
            // pracoviště naklopit ani zvednout.
            var forward = smerPodlePohledu || head.parent == null
                ? head.forward
                : head.parent.forward;
            forward.y = 0f;

            if (forward.sqrMagnitude < 0.0001f) forward = Vector3.forward;
            forward.Normalize();

            // Dokud se výška nezměřila, zůstává ta ze scény — lepší než
            // posadit pracoviště podle polohy hlavy, která se teprve ustaluje.
            var y = _maKalibraci ? CilovaVyskaKorene() : transform.position.y;
            var headGround = new Vector3(head.position.x, y, head.position.z);

            transform.position = headGround + forward * forwardDistance;

            if (matchHeadYaw)
                transform.rotation = Quaternion.LookRotation(forward, Vector3.up);
        }

        /// <summary>
        /// Změří výšku očí a od té chvíle se podle ní sází pracoviště.
        ///
        /// Volá se jednou na začátku session, kdy participant stojí nebo
        /// sedí tak, jak bude měřit. Vrací naměřenou výšku, ať ji má kdo
        /// zapsat do dat.
        /// </summary>
        public float Kalibrovat()
        {
            if (head == null)
            {
                Debug.LogWarning("[WorkspaceLayout] Není nastavená hlava — kalibrace přeskočena.", this);
                return 0f;
            }

            // BEZ REFERENCE SE RADĚJI NEKALIBRUJE. Odstup se počítá od ní;
            // kdyby chyběla, bral by se počátek pracoviště u podlahy a celá
            // stavební plocha by skončila sedmdesát centimetrů NAD očima.
            // Tichý nesmysl je horší než ponechaná výška ze scény.
            if (vyskovaReference == null)
            {
                Debug.LogError("[WorkspaceLayout] Chybí výšková reference (BuildAnchor) — "
                               + "výška se nekalibruje a zůstává ze scény.", this);
                return 0f;
            }

            _vyskaOci = head.position.y;
            _maKalibraci = true;

            RecenterToHead();

            Debug.Log("[WorkspaceLayout] Výška očí " + _vyskaOci.ToString("F2")
                      + " m, stavební plocha " + (_vyskaOci - odstupPodOcima).ToString("F2") + " m.");
            return _vyskaOci;
        }

        /// <summary>
        /// Nastaví dříve naměřenou výšku, aniž by se měřila znovu.
        ///
        /// TÍMHLE SE DRŽÍ GEOMETRIE KONSTANTNÍ MEZI PODMÍNKAMI: hlasová
        /// a klasická session téhož participanta musí mít plochu ve stejné
        /// výšce, jinak by se rozdíl mezi nimi zčásti měřil na tom, že si
        /// mezitím sedl.
        /// </summary>
        public void PouzitVysku(float vyskaOci)
        {
            if (vyskaOci <= 0f) return;

            _vyskaOci = vyskaOci;
            _maKalibraci = true;
            RecenterToHead();
        }

        /// <summary>
        /// Kam posadit počátek pracoviště, aby stavební plocha vyšla
        /// odstupPodOcima pod očima.
        /// </summary>
        private float CilovaVyskaKorene()
        {
            // Jak vysoko nad počátkem reference leží. Počítá se ve světových
            // jednotkách, takže případné měřítko pracoviště nevadí.
            var nadPocatkem = vyskovaReference != null
                ? vyskovaReference.position.y - transform.position.y
                : 0f;

            return _vyskaOci - odstupPodOcima - nadPocatkem;
        }

        /// <summary>Vrátí pracoviště na pozici, kde bylo při startu scény.</summary>
        [ContextMenu("Vrátit na výchozí pozici")]
        public void ResetToOriginal()
        {
            transform.position = _originalPosition;
            transform.rotation = _originalRotation;
        }

        /// <summary>Vzdálenosti od hlavy k důležitým bodům — pro kontrolu dosahu.</summary>
        public string DescribeReach(params Transform[] points)
        {
            if (head == null) return "hlava není nastavená";

            var sb = new System.Text.StringBuilder();
            foreach (var p in points)
            {
                if (p == null) continue;
                sb.Append(p.name)
                  .Append('=')
                  .Append((Vector3.Distance(head.position, p.position) * 100f).ToString("F0"))
                  .Append(" cm  ");
            }
            return sb.ToString();
        }
    }
}
