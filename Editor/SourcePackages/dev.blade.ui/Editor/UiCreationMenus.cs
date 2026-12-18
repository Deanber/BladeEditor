namespace BladeEditor;

using BladeEngine.UI;

/// <summary>Editor creation entries owned by the UI package; no UI tree is created while registering.</summary>
public static class UiCreationMenus
{
    public static IDisposable Register(IEditorMenuRegistry registry, Action createCanvas,
        Action<UiElement> createElement, Action createEventSystem, Func<bool>? canCreate = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(createCanvas);
        ArgumentNullException.ThrowIfNull(createElement);
        ArgumentNullException.ThrowIfNull(createEventSystem);
        var leases = new List<IDisposable>();
        try
        {
            Add("Canvas", createCanvas);
            foreach (var element in Enum.GetValues<UiElement>())
            {
                var captured = element;
                string label = element switch
                {
                    UiElement.VideoPlayer => "Video Player", UiElement.RawImage => "Raw Image", UiElement.ScrollView => "Scroll View",
                    UiElement.InputField => "Input Field", UiElement.TextMeshProUGUI => "TextMeshPro - Text",
                    UiElement.TmpInputField => "Input Field - TextMeshPro", UiElement.TmpDropdown => "Dropdown - TextMeshPro",
                    UiElement.VectorGraphic => "Vector Graphic", _ => element.ToString()
                };
                Add(label, () => createElement(captured));
            }
            Add("Event System", createEventSystem);
            return new Registration(leases);
        }
        catch { for (int i = leases.Count - 1; i >= 0; i--) leases[i].Dispose(); throw; }

        void Add(string label, Action create) => leases.Add(GameObjectCreationMenu.Register(registry,
            "UI/" + label, create, canCreate: canCreate));
    }

    private sealed class Registration(List<IDisposable> leases) : IDisposable
    {
        public void Dispose()
        {
            for (int i = leases.Count - 1; i >= 0; i--) leases[i].Dispose();
            leases.Clear();
        }
    }
}
