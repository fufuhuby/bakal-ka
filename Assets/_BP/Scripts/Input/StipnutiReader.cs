using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Inputs.Readers;

namespace BP.Input
{
    /// <summary>
    /// Štípnutí ruky jako tlačítko úchopu, odolné proti zákmitům.
    ///
    /// PROČ NE READER ZE VZORKU XRI: ten bere stisk v tom snímku, kdy síla
    /// štípnutí dosáhne prahu, a pouští v tom snímku, kdy pod něj klesne.
    /// V logu z brýlí to dělalo dvě věci:
    ///  - volně svěšená ruka s prsty u sebe hlásila desítky „štípnutí"
    ///    dlouhých 40–300 ms a jedno z nich chytilo a hned pustilo objekt,
    ///    což se počítalo jako položení mimo toleranci;
    ///  - krátký propad sledování uprostřed přenášení objekt upustil.
    ///
    /// Proto dvě zpoždění: stisk platí, až když štípnutí chvíli vydrží,
    /// a puštění, až když je ruka chvíli opravdu rozevřená.
    /// </summary>
    [DefaultExecutionOrder(XRInteractionUpdateOrder.k_XRInputDeviceButtonReader)]
    public class StipnutiReader : MonoBehaviour, IXRInputButtonReader
    {
        [SerializeField] private XRInputButtonReader m_ValueInput = new XRInputButtonReader("Value");

        [Tooltip("Od jaké síly štípnutí se počítá stisk.")]
        [Range(0f, 1f)] [SerializeField] private float pressThreshold = 0.95f;

        [Tooltip("Pod jakou sílu musí štípnutí klesnout, aby se pustilo. " +
                 "Výrazně níž než stisk: při přenášení síla kolísá.")]
        [Range(0f, 1f)] [SerializeField] private float releaseThreshold = 0.6f;

        [Tooltip("Jak dlouho musí štípnutí vydržet, než se počítá (s). " +
                 "Zákmity volné ruky trvají 0,04–0,3 s.")]
        [SerializeField] private float minDrzeni = 0.12f;

        [Tooltip("Jak dlouho musí být ruka rozevřená, než se pustí (s).")]
        [SerializeField] private float minPusteni = 0.10f;

        public XRInputButtonReader valueInput
        {
            get => m_ValueInput;
            set => XRInputReaderUtility.SetInputProperty(ref m_ValueInput, value, this);
        }

        private bool _performed;
        private bool _wasPerformed;
        private bool _wasCompleted;
        private float _nad;
        private float _pod;

        private void OnEnable()
        {
            if (m_ValueInput != null) m_ValueInput.EnableDirectActionIfModeUsed();
        }

        private void OnDisable()
        {
            if (m_ValueInput != null) m_ValueInput.DisableDirectActionIfModeUsed();
            _performed = false;
            _nad = _pod = 0f;
        }

        private void Update()
        {
            var prev = _performed;
            var sila = m_ValueInput.ReadValue();
            var dt = Time.unscaledDeltaTime;

            if (!_performed)
            {
                _nad = sila >= pressThreshold ? _nad + dt : 0f;
                if (_nad >= minDrzeni)
                {
                    _performed = true;
                    _pod = 0f;
                }
            }
            else
            {
                _pod = sila <= releaseThreshold ? _pod + dt : 0f;
                if (_pod >= minPusteni)
                {
                    _performed = false;
                    _nad = 0f;
                }
            }

            _wasPerformed = !prev && _performed;
            _wasCompleted = prev && !_performed;
        }

        public bool ReadIsPerformed() => _performed;
        public bool ReadWasPerformedThisFrame() => _wasPerformed;
        public bool ReadWasCompletedThisFrame() => _wasCompleted;
        public float ReadValue() => m_ValueInput.ReadValue();
        public bool TryReadValue(out float value) => m_ValueInput.TryReadValue(out value);
    }
}
