using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using FaunaLens;

namespace FaunaLens.Services;

// Telas secundárias (packs): só aplicam o fundo do app ao conteúdo. O app tem uma única tela principal
// (identificação), então não há mais rodapé de navegação.
public static class BottomNavigation
{
    public static View Wrap(Activity activity, View content)
    {
        var wrapper = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        HudBackground.Apply(wrapper, activity);
        wrapper.AddView(content, new LinearLayout.LayoutParams(-1, 0, 1f));
        return wrapper;
    }
}
