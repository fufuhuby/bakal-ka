using System;
using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace BP.Input
{
    /// <summary>
    /// Offline přepis řeči přímo v brýlích (Vosk, český graf povelů).
    ///
    /// PROČ OFFLINE: hlas šel dřív přes OpenAI. Na to padala ~polovina času
    /// hlasového bloku (měřeno: 26–52 % čistého času čekalo na odpověď),
    /// bez kreditu na účtu přestal hlas fungovat úplně a nahrávky participantů
    /// odcházely mimo brýle. Tady neodchází nic a odpověď je místní.
    ///
    /// PROČ GRAF S PEVNÝM SLOVNÍKEM: Vosk slyší jen ~80 slov ze souboru
    /// Tools/OfflineVoice/cs-slovnik.txt. Nemůže si vymyslet větu z ticha
    /// (OpenAI vracel třeba „TITULKY VYCOFANOVÁNY") a je rychlý.
    ///
    /// Načítání i přepis běží MIMO HLAVNÍ VLÁKNO. Načtení modelu zabere vteřinu
    /// až dvě a přepis promluvy desítky milisekund — na hlavním vlákně by obojí
    /// zadrhlo obraz a Quest by ukázal přesýpací hodiny.
    /// </summary>
    internal sealed class VoskPrepis
    {
        public const string JmenoModelu = "bp-cs-povely";

        public bool Pripraveno { get; private set; }
        public string Chyba { get; private set; }

        private IntPtr _model = IntPtr.Zero;
        private IntPtr _rozpoznavac = IntPtr.Zero;

        // Jeden rozpoznávač sdílí přepis i uvolnění. Kdyby se model uvolnil
        // uprostřed přepisu (konec aplikace), spadla by nativní knihovna.
        private readonly object _zamek = new object();

        /// <summary>
        /// Připraví model. Korutina: kopírování ze StreamingAssets musí na
        /// hlavní vlákno, rozbalení a načtení jdou na pozadí.
        /// </summary>
        public IEnumerator Pripravit(int vzorkovani)
        {
            var uloziste = Path.Combine(Application.persistentDataPath, "offline-hlas");
            var zip = Path.Combine(uloziste, JmenoModelu + ".zip");
            var slozka = Path.Combine(uloziste, JmenoModelu);
            var zdroj = Path.Combine(Application.streamingAssetsPath, "OfflineVoice", JmenoModelu + ".zip");

            byte[] data = null;

            // NA ANDROIDU NENÍ StreamingAssets SLOŽKA, ale kus APK. Číst se
            // z něj dá jen přes UnityWebRequest; File.ReadAllBytes by
            // skončil na „soubor neexistuje".
#if UNITY_ANDROID && !UNITY_EDITOR
            using (var pozadavek = UnityWebRequest.Get(zdroj))
            {
                yield return pozadavek.SendWebRequest();
                if (pozadavek.result != UnityWebRequest.Result.Success)
                {
                    Chyba = "model se nenašel v aplikaci";
                    Debug.LogError("[Vosk] Model nejde přečíst: " + pozadavek.error);
                    yield break;
                }
                data = pozadavek.downloadHandler.data;
            }
#else
            if (!File.Exists(zdroj))
            {
                Chyba = "model se nenašel v aplikaci";
                Debug.LogError("[Vosk] Chybí " + zdroj);
                yield break;
            }
            data = File.ReadAllBytes(zdroj);
#endif

            var uloha = Task.Run(() => Nacist(data, uloziste, zip, slozka, vzorkovani));
            while (!uloha.IsCompleted) yield return null;

            if (uloha.IsFaulted)
            {
                var vyjimka = uloha.Exception != null ? uloha.Exception.GetBaseException() : null;
                Chyba = "offline model se nenačetl";
                Debug.LogError("[Vosk] " + (vyjimka != null ? vyjimka.ToString() : "neznámá chyba"));
                yield break;
            }

            Pripraveno = true;
            Debug.Log("[Vosk] Model připraven: " + slozka);
        }

        private void Nacist(byte[] data, string uloziste, string zip, string slozka, int vzorkovani)
        {
            Directory.CreateDirectory(uloziste);

            // NOVÝ MODEL V NOVÉM BUILDU musí přepsat starý. Rozbalená složka
            // přežívá mezi instalacemi, takže se pozná podle velikosti zipu —
            // kdyby se jen kontrolovalo, jestli složka existuje, brýle by
            // dál používaly starý slovník a nová slova by nikdy neslyšely.
            var zmena = !File.Exists(zip) || new FileInfo(zip).Length != data.Length;
            if (zmena)
            {
                File.WriteAllBytes(zip, data);
                if (Directory.Exists(slozka)) Directory.Delete(slozka, true);
            }

            if (!Directory.Exists(slozka))
                ZipFile.ExtractToDirectory(zip, uloziste);

            lock (_zamek)
            {
                VoskNative.vosk_set_log_level(-1);

                _model = VoskNative.vosk_model_new(slozka);
                if (_model == IntPtr.Zero) throw new IOException("Vosk model nejde načíst: " + slozka);

                _rozpoznavac = VoskNative.vosk_recognizer_new(_model, vzorkovani);
                if (_rozpoznavac == IntPtr.Zero) throw new IOException("Vosk rozpoznávač nejde vytvořit.");

                // Jistota u každého slova — bez ní se nedá poznat zakašlání,
                // které rozpoznávač s pevným slovníkem „přiřadil" barvě.
                VoskNative.vosk_recognizer_set_words(_rozpoznavac, 1);
            }
        }

        /// <summary>
        /// Přepíše jednu promluvu (16bit PCM mono). Vrací surový JSON od Vosku.
        /// Volá se MIMO HLAVNÍ VLÁKNO; JSON se rozebere až na hlavním.
        /// </summary>
        public string Prepsat(short[] pcm)
        {
            lock (_zamek)
            {
                if (_rozpoznavac == IntPtr.Zero) return "{}";

                VoskNative.vosk_recognizer_reset(_rozpoznavac);
                VoskNative.vosk_recognizer_accept_waveform_s(_rozpoznavac, pcm, pcm.Length);
                return VoskNative.CistUtf8(VoskNative.vosk_recognizer_final_result(_rozpoznavac));
            }
        }

        public void Uvolnit()
        {
            lock (_zamek)
            {
                if (_rozpoznavac != IntPtr.Zero) VoskNative.vosk_recognizer_free(_rozpoznavac);
                if (_model != IntPtr.Zero) VoskNative.vosk_model_free(_model);
                _rozpoznavac = IntPtr.Zero;
                _model = IntPtr.Zero;
                Pripraveno = false;
            }
        }

        // ---- výsledek ----

        [Serializable]
        private class Slovo
        {
            public float conf;
            public string word;
        }

        [Serializable]
        private class Vysledek
        {
            public string text;
            public Slovo[] result;
        }

        /// <summary>
        /// Rozebere JSON od Vosku na text a nejnižší jistotu ze slov.
        /// Nejnižší, ne průměrná: jedno nejisté slovo v povelu stačí, aby
        /// vznikl špatný objekt, a průměr by ho schoval mezi jistými.
        /// </summary>
        public static string Rozebrat(string json, out float jistota)
        {
            jistota = 1f;
            var v = JsonUtility.FromJson<Vysledek>(string.IsNullOrEmpty(json) ? "{}" : json);
            if (v == null) return "";

            if (v.result != null && v.result.Length > 0)
            {
                jistota = 1f;
                foreach (var s in v.result) jistota = Mathf.Min(jistota, s.conf);
            }

            return v.text ?? "";
        }
    }
}
