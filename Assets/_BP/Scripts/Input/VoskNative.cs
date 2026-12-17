using System;
using System.Runtime.InteropServices;
using System.Text;

namespace BP.Input
{
    /// <summary>
    /// Holé napojení na nativní knihovnu Vosk (offline rozpoznávání řeči).
    ///
    /// PŮVOD: převzato od vedoucího práce (ZCU-KPV/Mini_AI_Project,
    /// Assets/Scripts/VoskNative.cs, commit 19a56fd). Změna: jméno knihovny
    /// podle platformy.
    ///
    /// PROČ DVĚ JMÉNA: Android ke jménu sám přidá „lib" a hledá libvosk.so,
    /// Windows nepřidá nic. Pod jménem „vosk" by editor knihovnu libvosk.dll
    /// nenašel a hlas by šel vyzkoušet jen v brýlích.
    /// </summary>
    internal static class VoskNative
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        private const string Knihovna = "vosk";
#else
        private const string Knihovna = "libvosk";
#endif

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void vosk_set_log_level(int level);

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr vosk_model_new([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void vosk_model_free(IntPtr model);

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int vosk_model_find_word(IntPtr model, [MarshalAs(UnmanagedType.LPUTF8Str)] string word);

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr vosk_recognizer_new(IntPtr model, float sampleRate);

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void vosk_recognizer_free(IntPtr recognizer);

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void vosk_recognizer_set_words(IntPtr recognizer, int words);

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void vosk_recognizer_reset(IntPtr recognizer);

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int vosk_recognizer_accept_waveform_s(IntPtr recognizer, short[] data, int samples);

        [DllImport(Knihovna, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr vosk_recognizer_final_result(IntPtr recognizer);

        /// <summary>
        /// Přečte řetězec, který vrátil Vosk. Ukazatel patří knihovně a platí
        /// jen do dalšího volání nad stejným rozpoznávačem.
        /// </summary>
        internal static string CistUtf8(IntPtr ukazatel)
        {
            if (ukazatel == IntPtr.Zero) return "{}";

            var delka = 0;
            while (delka < 65536 && Marshal.ReadByte(ukazatel, delka) != 0) delka++;
            if (delka == 65536) throw new InvalidOperationException("Vosk vrátil nesmyslně dlouhý výsledek.");

            var bajty = new byte[delka];
            Marshal.Copy(ukazatel, bajty, 0, delka);
            return Encoding.UTF8.GetString(bajty);
        }
    }
}
