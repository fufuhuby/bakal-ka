using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Networking;

namespace BP.Logging
{
    /// <summary>
    /// Posílá dohrané session zkrácené verze rovnou z brýlí do Tursa.
    ///
    /// PROČ: bez toho se data do cloudu dostala jen přes kabel a počítač.
    /// Teď jsou v Tursu pár vteřin po dohrání.
    ///
    /// JAK: na konci session se do fronty (soubor v brýlích) zapíše, které
    /// CSV k ní patří. Fronta se zkouší odeslat hned a pak při každém
    /// spuštění aplikace — výpadek Wi-Fi tak nic neztratí. CSV v brýlích
    /// zůstávají jako primární záznam; cloud je kopie.
    ///
    /// CO SE POSÍLÁ: totéž, co z CSV staví Tools/databaze.py — tabulky
    /// session, blok, udalost a hlas. Parsování je přepis té samé logiky,
    /// aby data z brýlí a z počítače vypadala v databázi stejně.
    ///
    /// OPAKOVANÉ ODESLÁNÍ NEVADÍ: před zápisem se řádky téže session
    /// (podle názvů souborů) smažou, celé to běží v jedné transakci.
    ///
    /// PŘÍSTUP: Resources/TursoDb.txt, první řádek adresa databáze, druhý
    /// token. Soubor je v .gitignore a vyrábí ho `python Tools/turso.py
    /// --klic-pro-bryle`. Bez něj se nic neodesílá a aplikace běží dál.
    /// </summary>
    public class TursoOdesilac : MonoBehaviour
    {
        private const string FrontaSlozka = "turso_fronta";

        [Tooltip("Posílat i session odehrané v editoru (Play). Vypnuto, aby se " +
                 "zkoušení na počítači nemíchalo s daty z brýlí.")]
        [SerializeField] private bool odesilatZEditoru = false;

        private string _url;
        private string _token;
        private bool _odesilaSe;

        public static TursoOdesilac Instance { get; private set; }

        private void Awake()
        {
            Instance = this;

            var klic = Resources.Load<TextAsset>("TursoDb");
            if (klic == null)
            {
                Debug.Log("[Turso] Resources/TursoDb.txt chybí — online odesílání vypnuté.");
                return;
            }

            var radky = klic.text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (radky.Length < 2) return;

            _url = radky[0].Trim().Replace("libsql://", "https://").TrimEnd('/');
            if (!_url.StartsWith("http")) _url = "https://" + _url;
            _token = radky[1].Trim();
        }

        private void Start() => OdeslatFrontu();

        public bool Zapnuto => !string.IsNullOrEmpty(_url) && !string.IsNullOrEmpty(_token);

        private static string Slozka =>
            Path.Combine(Application.persistentDataPath, "BP_Data", FrontaSlozka);

        /// <summary>Zařadí session do fronty a hned ji zkusí odeslat.</summary>
        public void ZaraditSession(string souhrn, IList<string> bloky)
        {
            if (!Zapnuto || string.IsNullOrEmpty(souhrn)) return;
            if (Application.isEditor && !odesilatZEditoru) return;

            try
            {
                Directory.CreateDirectory(Slozka);
                var sb = new StringBuilder();
                sb.AppendLine(souhrn);
                foreach (var b in bloky) if (!string.IsNullOrEmpty(b)) sb.AppendLine(b);
                File.WriteAllText(Path.Combine(Slozka,
                    Path.GetFileNameWithoutExtension(souhrn) + ".txt"), sb.ToString());
            }
            catch (Exception e)
            {
                Debug.LogError("[Turso] Frontu se nepodařilo zapsat: " + e.Message);
                return;
            }

            OdeslatFrontu();
        }

        public void OdeslatFrontu()
        {
            if (!Zapnuto || _odesilaSe || !Directory.Exists(Slozka)) return;
            StartCoroutine(Odeslat());
        }

        private IEnumerator Odeslat()
        {
            _odesilaSe = true;

            foreach (var uloha in Directory.GetFiles(Slozka, "*.txt"))
            {
                string telo;
                try
                {
                    var soubory = File.ReadAllLines(uloha);
                    telo = SestavitDavku(soubory);
                }
                catch (Exception e)
                {
                    Debug.LogError("[Turso] " + Path.GetFileName(uloha) + " nejde přečíst: " + e.Message);
                    continue;
                }

                using (var req = new UnityWebRequest(_url + "/v2/pipeline", "POST"))
                {
                    req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(telo));
                    req.downloadHandler = new DownloadHandlerBuffer();
                    req.SetRequestHeader("Content-Type", "application/json");
                    req.SetRequestHeader("Authorization", "Bearer " + _token);
                    req.timeout = 30;

                    yield return req.SendWebRequest();

                    var odpoved = req.downloadHandler != null ? req.downloadHandler.text : "";
                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        // Bez sítě nemá cenu zkoušet další úlohy; zkusí se příště.
                        Debug.LogWarning("[Turso] Odeslání se nepovedlo (" + req.responseCode + " "
                                         + req.error + "), zůstává ve frontě.");
                        break;
                    }

                    // Dávka je podmíněná: při chybě kteréhokoli příkazu se
                    // provede ROLLBACK a COMMIT ne. Jestli prošel COMMIT,
                    // pozná se z odpovědi — chyba se v ní objeví jako "error".
                    if (!DavkaProsla(odpoved))
                    {
                        Debug.LogError("[Turso] Databáze dávku odmítla, zůstává ve frontě: "
                                       + Zkratit(odpoved, 600));
                        continue;
                    }

                    File.Delete(uloha);
                    Debug.Log("[Turso] Odesláno: " + Path.GetFileNameWithoutExtension(uloha));
                }
            }

            _odesilaSe = false;
        }

        private static bool DavkaProsla(string odpoved)
        {
            // step_results obsahuje null u kroků, které neproběhly; chyby
            // jsou ve step_errors. Stačí, že žádná chyba nepřišla.
            if (string.IsNullOrEmpty(odpoved)) return false;
            if (odpoved.Contains("\"type\":\"error\"")) return false;
            var i = odpoved.IndexOf("\"step_errors\"", StringComparison.Ordinal);
            if (i < 0) return false;
            var konec = odpoved.IndexOf(']', i);
            if (konec < 0) return false;
            var chyby = odpoved.Substring(i, konec - i);
            return !chyby.Contains("message");
        }

        private static string Zkratit(string s, int n) =>
            s == null ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…");

        // =============================================================
        // Sestavení dávky — přepis Tools/databaze.py
        // =============================================================

        private static readonly Regex VzorHlas = new Regex(
            "prepis=\"(?<prepis>[^\"]*)\"" +
            "(?:\\s+rec=(?<rec>[\\d,\\.]+)s)?" +
            "(?:\\s+rozpoznani=(?<rozp>[\\d,\\.]+)s)?" +
            "(?:\\s+hlasitost=(?<hlas>[\\d,\\.]+))?" +
            "(?:\\s+sum=(?<sum>[\\d,\\.]+))?" +
            "(?:\\s+prah=(?<prah>[\\d,\\.]+))?" +
            "(?:\\s+duvod=(?<duvod>.+))?");

        private static readonly string[] SouhrnSloupce =
        {
            "cisty_cas_s:f", "postihu:i", "postih_s:f", "kroku_hotovo:i", "kroku_celkem:i",
            "spatnych_objektu:i", "odmitnutych_pokladek:i", "sekundarni_bezela:i",
            "aktivaci:i", "zasahu:i", "hit_rate:f", "prum_rt_s:f",
            "predloha_na_vyzadani:i", "odkryti:i", "odkryti_s:f",
        };

        private class Csv
        {
            public Dictionary<string, string> Hlavicka = new Dictionary<string, string>();
            public List<Dictionary<string, string>> Radky = new List<Dictionary<string, string>>();
        }

        private static Csv Cti(string cesta)
        {
            var csv = new Csv();
            string[] sloupce = null;

            foreach (var surovy in File.ReadAllLines(cesta, Encoding.UTF8))
            {
                var radek = surovy.TrimStart('\uFEFF');
                if (radek.Length == 0) continue;

                if (radek[0] == '#')
                {
                    var kus = radek.TrimStart('#', ' ').Split(new[] { ';' }, 2);
                    if (kus.Length == 2) csv.Hlavicka[kus[0].Trim()] = kus[1].Trim();
                    continue;
                }

                if (sloupce == null)
                {
                    sloupce = radek.Split(';');
                    for (var i = 0; i < sloupce.Length; i++) sloupce[i] = sloupce[i].Trim();
                    continue;
                }

                var h = radek.Split(';');
                if (h.Length != sloupce.Length) continue;

                var d = new Dictionary<string, string>();
                for (var i = 0; i < sloupce.Length; i++) d[sloupce[i]] = h[i];
                csv.Radky.Add(d);
            }

            return csv;
        }

        private static string Get(Dictionary<string, string> d, string k)
        {
            string v;
            return d != null && d.TryGetValue(k, out v) ? v : null;
        }

        private static double? Cislo(string text)
        {
            if (text == null) return null;
            text = text.Trim().Replace(",", ".");
            if (text.Length == 0) return null;
            double v;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                ? v : (double?)null;
        }

        private static long? Cele(string text)
        {
            var h = Cislo(text);
            return h.HasValue ? (long)h.Value : (long?)null;
        }

        private static string CasZeJmena(string jmeno)
        {
            var m = Regex.Match(jmeno, "_(\\d{8})_(\\d{6})$");
            if (!m.Success) return null;
            var d = m.Groups[1].Value;
            var t = m.Groups[2].Value;
            return d.Substring(0, 4) + "-" + d.Substring(4, 2) + "-" + d.Substring(6, 2) + " "
                   + t.Substring(0, 2) + ":" + t.Substring(2, 2) + ":" + t.Substring(4, 2);
        }

        private static void VerzeAOvladani(Csv csv, out string verze, out string ovladani)
        {
            verze = null;
            var mnozina = new HashSet<string>();

            foreach (var r in csv.Radky)
            {
                var detail = Get(r, "detail") ?? "";
                if (detail.StartsWith("verze=")) verze = detail.Substring(6).Trim();
                var m = Regex.Match(detail, "ovladani=(\\w+)");
                if (m.Success && m.Groups[1].Value != "nic") mnozina.Add(m.Groups[1].Value);
            }

            if (verze == null) verze = "plna";

            if (mnozina.Count > 1) ovladani = "smisene";
            else
            {
                ovladani = null;
                foreach (var o in mnozina) ovladani = o;
            }
        }

        /// <summary>
        /// Jedna dávka (Hrana batch) pro celou session. Každý krok běží jen
        /// tehdy, když prošel předchozí; při chybě se transakce vrátí.
        /// </summary>
        private static string SestavitDavku(string[] soubory)
        {
            var souhrnCesta = soubory[0].Trim();
            var souhrnJmeno = Path.GetFileName(souhrnCesta);
            var souhrn = Cti(souhrnCesta);

            var bloky = new List<string>();
            for (var i = 1; i < soubory.Length; i++)
            {
                var c = soubory[i].Trim();
                if (c.Length > 0 && File.Exists(c)) bloky.Add(c);
            }

            var d = new Davka();
            d.Prikaz("BEGIN");

            // Úklid předchozího pokusu o tutéž session.
            var jmenaBloku = new List<object>();
            foreach (var b in bloky) jmenaBloku.Add(Path.GetFileName(b));

            if (jmenaBloku.Count > 0)
            {
                var otazniky = string.Join(",", Opakuj("?", jmenaBloku.Count));
                var pod = "SELECT id FROM blok WHERE soubor IN (" + otazniky + ")";
                d.Prikaz("DELETE FROM hlas WHERE blok_id IN (" + pod + ")", jmenaBloku.ToArray());
                d.Prikaz("DELETE FROM udalost WHERE blok_id IN (" + pod + ")", jmenaBloku.ToArray());
                d.Prikaz("DELETE FROM blok WHERE soubor IN (" + otazniky + ")", jmenaBloku.ToArray());
            }
            d.Prikaz("DELETE FROM session WHERE soubor = ?", souhrnJmeno);

            // ---- session ----
            var mereno = souhrn.Radky.FindAll(r => Get(r, "trenink") == "0");
            var dokoncena = mereno.Count > 0 && mereno.TrueForAll(r =>
                Cele(Get(r, "kroku_hotovo")) == Cele(Get(r, "kroku_celkem")));

            var maSession = mereno.Count > 0;
            if (maSession)
            {
                d.Prikaz("INSERT INTO session (participant, skupina, podminka, konec, dokoncena, soubor, bryle, zarizeni)"
                         + " VALUES (?,?,?,?,?,?,?,?)",
                    Get(souhrn.Hlavicka, "participant") ?? "?",
                    Cele(Get(souhrn.Hlavicka, "skupina")),
                    Get(mereno[0], "podminka"),
                    Get(souhrn.Hlavicka, "ukonceno") ?? CasZeJmena(Path.GetFileNameWithoutExtension(souhrnJmeno)),
                    dokoncena ? 1L : 0L,
                    souhrnJmeno,
                    Get(souhrn.Hlavicka, "bryle"),
                    Get(souhrn.Hlavicka, "zarizeni"));
            }

            // ---- bloky ----
            var pouzite = new HashSet<Dictionary<string, string>>();

            foreach (var cesta in bloky)
            {
                var jmeno = Path.GetFileName(cesta);
                var csv = Cti(cesta);

                string verze, ovladani;
                VerzeAOvladani(csv, out verze, out ovladani);

                var poradi = Cele(Get(csv.Hlavicka, "block"));
                var zacatek = Get(csv.Hlavicka, "started")
                              ?? CasZeJmena(Path.GetFileNameWithoutExtension(jmeno));

                // Řádek souhrnu pro blok: číslo od jedné, stejná šablona,
                // každý řádek nejvýš jednou (zopakovaný blok).
                Dictionary<string, string> radek = null;
                if (maSession && poradi.HasValue)
                {
                    foreach (var r in souhrn.Radky)
                    {
                        if (pouzite.Contains(r)) continue;
                        if (Cele(Get(r, "blok")) == poradi + 1
                            && Get(r, "sablona") == Get(csv.Hlavicka, "template"))
                        {
                            radek = r;
                            pouzite.Add(r);
                            break;
                        }
                    }
                }

                var sloupce = new List<string>
                {
                    "session_id", "participant", "poradi", "trenink", "podminka", "zatez",
                    "sablona", "zacatek", "zmereny", "verze", "ovladani", "ukonceni", "soubor"
                };
                var hodnoty = new List<object>
                {
                    radek != null ? new Sql("(SELECT id FROM session WHERE soubor = ?)", souhrnJmeno) : null,
                    Get(csv.Hlavicka, "participant") ?? "?",
                    poradi,
                    radek != null ? Cele(Get(radek, "trenink")) : (poradi == -1 ? 1L : 0L),
                    Get(csv.Hlavicka, "condition"),
                    Get(csv.Hlavicka, "load"),
                    Get(csv.Hlavicka, "template"),
                    zacatek,
                    radek != null ? 1L : 0L,
                    verze,
                    ovladani,
                    radek != null ? Get(radek, "ukonceni") : null,
                    jmeno,
                };

                foreach (var s in SouhrnSloupce)
                {
                    var kus = s.Split(':');
                    sloupce.Add(kus[0]);
                    var text = radek != null ? Get(radek, kus[0]) : null;
                    hodnoty.Add(kus[1] == "i" ? (object)Cele(text) : Cislo(text));
                }

                d.Insert("blok", sloupce, hodnoty);

                var blokId = new Sql("(SELECT id FROM blok WHERE soubor = ?)", jmeno);

                foreach (var r in csv.Radky)
                {
                    d.Insert("udalost",
                        new List<string> { "blok_id", "t", "udalost", "krok", "tvar", "barva",
                                           "velikost", "pos_err_m", "rot_err_deg", "rt_s", "detail" },
                        new List<object> { blokId, Cislo(Get(r, "t")), Prazdne(Get(r, "event")),
                                           Cele(Get(r, "step")), Prazdne(Get(r, "shape")),
                                           Prazdne(Get(r, "color")), Prazdne(Get(r, "size")),
                                           Cislo(Get(r, "pos_err_m")), Cislo(Get(r, "rot_err_deg")),
                                           Cislo(Get(r, "rt_s")), Prazdne(Get(r, "detail")) });

                    var detail = Get(r, "detail") ?? "";
                    if (!detail.Contains("prepis=")) continue;

                    var m = VzorHlas.Match(detail);
                    if (!m.Success) continue;

                    var duvod = m.Groups["duvod"].Success ? m.Groups["duvod"].Value : null;
                    if (duvod != null && duvod.StartsWith("->")) duvod = null;

                    d.Insert("hlas",
                        new List<string> { "blok_id", "udalost_id", "t", "vysledek", "prepis",
                                           "nahravka_s", "rozpoznani_s", "hlasitost", "sum", "prah", "duvod" },
                        new List<object> { blokId, new Sql("last_insert_rowid()"), Cislo(Get(r, "t")),
                                           Prazdne(Get(r, "event")), m.Groups["prepis"].Value,
                                           Skup(m, "rec"), Skup(m, "rozp"), Skup(m, "hlas"),
                                           Skup(m, "sum"), Skup(m, "prah"), duvod });
                }
            }

            d.Prikaz("COMMIT");
            return d.Json();
        }

        private static string[] Opakuj(string s, int n)
        {
            var a = new string[n];
            for (var i = 0; i < n; i++) a[i] = s;
            return a;
        }

        private static object Skup(Match m, string nazev) =>
            m.Groups[nazev].Success ? Cislo(m.Groups[nazev].Value) : null;

        private static string Prazdne(string s) => string.IsNullOrEmpty(s) ? null : s;

        /// <summary>Kus SQL místo hodnoty (poddotaz), s vlastními parametry.</summary>
        private class Sql
        {
            public readonly string Text;
            public readonly object[] Args;
            public Sql(string text, params object[] args) { Text = text; Args = args; }
        }

        /// <summary>Hrana batch: kroky podmíněné úspěchem předchozího.</summary>
        private class Davka
        {
            private readonly StringBuilder _kroky = new StringBuilder();
            private int _pocet;

            public void Insert(string tabulka, List<string> sloupce, List<object> hodnoty)
            {
                var mista = new List<string>();
                var args = new List<object>();
                foreach (var h in hodnoty)
                {
                    var sql = h as Sql;
                    if (sql != null)
                    {
                        mista.Add(sql.Text);
                        args.AddRange(sql.Args);
                    }
                    else
                    {
                        mista.Add("?");
                        args.Add(h);
                    }
                }

                Prikaz("INSERT INTO " + tabulka + " (" + string.Join(", ", sloupce) + ") VALUES ("
                       + string.Join(", ", mista) + ")", args.ToArray());
            }

            public void Prikaz(string sql, params object[] args)
            {
                if (_pocet > 0) _kroky.Append(',');
                _kroky.Append('{');
                if (_pocet > 0)
                    _kroky.Append("\"condition\":{\"type\":\"ok\",\"step\":").Append(_pocet - 1).Append("},");
                _kroky.Append("\"stmt\":{\"sql\":").Append(Text(sql)).Append(",\"args\":[");
                for (var i = 0; i < args.Length; i++)
                {
                    if (i > 0) _kroky.Append(',');
                    _kroky.Append(Hodnota(args[i]));
                }
                _kroky.Append("]}}");
                _pocet++;
            }

            public string Json()
            {
                // Při chybě kteréhokoli kroku se transakce vrátí: ROLLBACK
                // běží jen tehdy, když COMMIT (poslední krok) neprošel.
                var rollback = "{\"condition\":{\"type\":\"not\",\"cond\":{\"type\":\"ok\",\"step\":"
                               + (_pocet - 1) + "}},\"stmt\":{\"sql\":\"ROLLBACK\"}}";
                return "{\"requests\":[{\"type\":\"batch\",\"batch\":{\"steps\":["
                       + _kroky + "," + rollback + "]}},{\"type\":\"close\"}]}";
            }

            private static string Hodnota(object v)
            {
                if (v == null) return "{\"type\":\"null\"}";
                if (v is long || v is int)
                    return "{\"type\":\"integer\",\"value\":\"" + Convert.ToInt64(v).ToString(CultureInfo.InvariantCulture) + "\"}";
                if (v is double || v is float)
                {
                    var d = Convert.ToDouble(v);
                    if (double.IsNaN(d) || double.IsInfinity(d)) return "{\"type\":\"null\"}";
                    return "{\"type\":\"float\",\"value\":" + d.ToString("R", CultureInfo.InvariantCulture) + "}";
                }
                return "{\"type\":\"text\",\"value\":" + Text(v.ToString()) + "}";
            }

            private static string Text(string s)
            {
                var sb = new StringBuilder("\"");
                foreach (var c in s)
                {
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                            else sb.Append(c);
                            break;
                    }
                }
                return sb.Append('"').ToString();
            }
        }
    }
}
