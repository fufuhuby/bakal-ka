using System.Collections.Generic;
using System.Globalization;
using BP.Core;
using BP.Logging;
using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Inputs;
using UnityEngine.XR.Interaction.Toolkit.Interactables;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

namespace BP.Input
{
    /// <summary>
    /// Diagnostika ovládání rukama (a ovladači): zapisuje, čím se ovládá,
    /// každý úchop, puštění a štípnutí, které nic nechytilo.
    ///
    /// PROČ: v brýlích se nedá dívat přes rameno. Bez záznamu zbývá jen popis
    /// „špatně se to chytá“, ze kterého nejde poznat, jestli ruka nedosáhla,
    /// jestli se ztratilo sledování, nebo jestli štípnutí nepoznal systém.
    ///
    /// KAM TO JDE: vždy do logcatu se značkou [Ruce]. Za běhu bloku navíc do
    /// CSV jako poznámka (Note) začínající „ruce:“, takže se dá spárovat
    /// s časem bloku a s chybami úlohy.
    ///
    /// Nic neovládá, jen se dívá — vypnutí komponenty měření nezmění.
    /// </summary>
    public class RukyDiagnostika : MonoBehaviour
    {
        [Tooltip("Odkud vzít logger běžícího bloku. Najde se sám.")]
        [SerializeField] private TrialManager trialManager;

        [Tooltip("Psát i do logcatu (Debug.Log). Do CSV se píše vždy, když běží blok.")]
        [SerializeField] private bool doKonzole = true;

        private sealed class Stav
        {
            public NearFarInteractor interaktor;
            public bool stipnuto;
            public float zacatekStipnuti;
            public bool chytiloBehemStipnuti;
            public float zacatekDrzeni;
        }

        private readonly List<Stav> _stavy = new List<Stav>();
        private XRInputModalityManager.InputMode _rezim = XRInputModalityManager.InputMode.None;
        private bool _rezimZapsan;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private void Awake()
        {
            if (trialManager == null)
                trialManager = FindAnyObjectByType<TrialManager>(FindObjectsInactive.Include);
        }

        private void OnEnable()
        {
            _stavy.Clear();

            // I neaktivní: ruce se zapínají až ve chvíli, kdy je brýle uvidí.
            foreach (var nf in FindObjectsByType<NearFarInteractor>(FindObjectsInactive.Include))
            {
                var s = new Stav { interaktor = nf };
                nf.selectEntered.AddListener(a => Chyceno(s, a));
                nf.selectExited.AddListener(a => Pusteno(s, a));
                _stavy.Add(s);
            }

            if (trialManager != null) trialManager.BlockStarted += ZacatekBloku;
        }

        private void OnDisable()
        {
            foreach (var s in _stavy)
            {
                if (s.interaktor == null) continue;
                s.interaktor.selectEntered.RemoveAllListeners();
                s.interaktor.selectExited.RemoveAllListeners();
            }
            _stavy.Clear();

            if (trialManager != null) trialManager.BlockStarted -= ZacatekBloku;
        }

        private void ZacatekBloku(BlockDefinition blok, int index)
        {
            // Na začátku bloku vždy, i když se režim nezměnil: každý blok má
            // vlastní CSV a bez toho by z něj nešlo poznat, čím se ovládalo.
            Zapsat("ovladani=" + Rezim(_rezim) + " (zacatek bloku)");
        }

        private void Update()
        {
            var rezim = XRInputModalityManager.currentInputMode.Value;
            if (rezim != _rezim || !_rezimZapsan)
            {
                if (_rezimZapsan) Zapsat("ovladani " + Rezim(_rezim) + " -> " + Rezim(rezim));
                else Zapsat("ovladani=" + Rezim(rezim));
                _rezim = rezim;
                _rezimZapsan = true;
            }

            foreach (var s in _stavy) HlidatStipnuti(s);
        }

        /// <summary>
        /// Štípnutí (u ovladače stisk spouště), které nic nechytilo. Právě to
        /// je typická potíž rukou: participant si myslí, že chytil, a systém
        /// buď štípnutí nepoznal, nebo v dosahu nic nebylo.
        /// </summary>
        private void HlidatStipnuti(Stav s)
        {
            var nf = s.interaktor;
            if (nf == null) return;

            var aktivni = nf.isActiveAndEnabled;
            var stisk = aktivni && nf.selectInput != null && nf.selectInput.ReadIsPerformed();

            if (stisk && !s.stipnuto)
            {
                s.stipnuto = true;
                s.zacatekStipnuti = Time.realtimeSinceStartup;
                s.chytiloBehemStipnuti = nf.hasSelection;
                return;
            }

            if (stisk && nf.hasSelection) s.chytiloBehemStipnuti = true;

            if (!stisk && s.stipnuto)
            {
                s.stipnuto = false;
                if (s.chytiloBehemStipnuti) return;

                var delka = Time.realtimeSinceStartup - s.zacatekStipnuti;
                string jmeno;
                var vzdalenost = NejblizsiChytitelny(Bod(nf), out jmeno);

                Zapsat("prazdne stipnuti ruka=" + Ruka(nf)
                       + " delka=" + delka.ToString("F2", Inv) + "s"
                       + " nejblizsi=" + jmeno
                       + " vzdalenost=" + Cm(vzdalenost)
                       + " hover=" + nf.interactablesHovered.Count
                       + (aktivni ? "" : " (sledovani ztraceno)"));
            }
        }

        private void Chyceno(Stav s, SelectEnterEventArgs a)
        {
            s.zacatekDrzeni = Time.realtimeSinceStartup;
            s.chytiloBehemStipnuti = true;

            var nf = s.interaktor;
            var cil = a.interactableObject.transform;

            Zapsat("uchop ruka=" + Ruka(nf)
                   + " objekt=" + cil.name
                   + " vzdalenost=" + Cm(Vector3.Distance(Bod(nf), cil.position)));
        }

        private void Pusteno(Stav s, SelectExitEventArgs a)
        {
            var nf = s.interaktor;
            var drzeno = Time.realtimeSinceStartup - s.zacatekDrzeni;

            // Puštění kvůli vypnutému interaktoru = ruka zmizela ze záběru
            // kamer. To participant nezavinil a v datech to musí být vidět.
            var duvod = a.isCanceled || !nf.isActiveAndEnabled ? " (sledovani ztraceno)" : "";

            Zapsat("pusteni ruka=" + Ruka(nf)
                   + " objekt=" + a.interactableObject.transform.name
                   + " drzeno=" + drzeno.ToString("F2", Inv) + "s" + duvod);
        }

        /// <summary>
        /// Odkud se měří: bod štípnutí (u ovladače hrot), ne objekt
        /// interaktoru. Ten sedí v počátku rigu a nehýbe se, takže první
        /// verze diagnostiky hlásila pořád stejných 88 cm.
        /// </summary>
        private static Vector3 Bod(NearFarInteractor nf)
        {
            var c = nf.nearInteractionCaster as Component;
            var caster = c != null ? c.GetComponent<UnityEngine.XR.Interaction.Toolkit.Interactors.Casters.InteractionCasterBase>() : null;
            if (caster != null && caster.castOrigin != null) return caster.castOrigin.position;
            return nf.transform.position;
        }

        private static float NejblizsiChytitelny(Vector3 bod, out string jmeno)
        {
            jmeno = "-";
            var nejlepsi = float.PositiveInfinity;

            foreach (var g in FindObjectsByType<XRGrabInteractable>(FindObjectsInactive.Exclude))
            {
                foreach (var c in g.colliders)
                {
                    if (c == null || !c.enabled) continue;
                    var d = Vector3.Distance(bod, c.ClosestPoint(bod));
                    if (d >= nejlepsi) continue;
                    nejlepsi = d;
                    jmeno = g.name;
                }
            }

            return nejlepsi;
        }

        private void Zapsat(string text)
        {
            if (doKonzole) Debug.Log("[Ruce] " + text);

            var logger = trialManager != null ? trialManager.Logger : null;
            if (logger != null && logger.IsOpen) logger.Log(LogEvent.Note, detail: "ruce: " + text);
        }

        private static string Ruka(XRBaseInteractor i)
        {
            switch (i.handedness)
            {
                case InteractorHandedness.Left: return "L";
                case InteractorHandedness.Right: return "P";
                default: return "?";
            }
        }

        private static string Rezim(XRInputModalityManager.InputMode m)
        {
            switch (m)
            {
                case XRInputModalityManager.InputMode.TrackedHand: return "ruce";
                case XRInputModalityManager.InputMode.MotionController: return "ovladace";
                default: return "nic";
            }
        }

        private static string Cm(float metry)
            => float.IsInfinity(metry) ? "-" : (metry * 100f).ToString("F1", Inv) + "cm";
    }
}
