using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

namespace BP.Core
{
    /// <summary>
    /// Zesvětlí objekt, když je v dosahu úchopu (ruka nebo paprsek na něj
    /// míří a štípnutí by ho chytilo).
    ///
    /// PROČ: ruka nemá spoušť ani vibraci. V logu z brýlí byla štípnutí
    /// držená 2–5 s, která nechytila nic — participant neměl jak poznat,
    /// že objekt v dosahu není. Platí stejně pro ovladače i pro obě
    /// podmínky, takže se tím srovnání hlas/menu nemění.
    /// </summary>
    public class UchopZvyrazneni : MonoBehaviour
    {
        private const float Zesvetleni = 0.45f;
        private static readonly int BaseColor = Shader.PropertyToID("_BaseColor");

        private XRGrabInteractable _grab;
        private ShapeInstance _instance;
        private MeshRenderer _renderer;
        private MaterialPropertyBlock _blok;
        private bool _zapnuto;

        private void Awake()
        {
            _grab = GetComponent<XRGrabInteractable>();
            _instance = GetComponent<ShapeInstance>();
            _renderer = GetComponentInChildren<MeshRenderer>();
            _blok = new MaterialPropertyBlock();
        }

        private void Update()
        {
            if (_grab == null || _renderer == null) return;

            var chci = _grab.isHovered && !_grab.isSelected
                       && (_instance == null || !_instance.IsFixed);
            if (chci == _zapnuto) return;
            _zapnuto = chci;

            var mat = _renderer.sharedMaterial;
            if (!chci || mat == null || !mat.HasProperty(BaseColor))
            {
                _renderer.SetPropertyBlock(null);
                return;
            }

            _renderer.GetPropertyBlock(_blok);
            _blok.SetColor(BaseColor, Color.Lerp(mat.GetColor(BaseColor), Color.white, Zesvetleni));
            _renderer.SetPropertyBlock(_blok);
        }

        private void OnDisable()
        {
            if (_renderer != null) _renderer.SetPropertyBlock(null);
            _zapnuto = false;
        }
    }
}
