using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Themify.App.Controls;
using Themify.Core.Services;

namespace Themify.App.Services;

/// <summary>Settings form for a hosted mod, generated from its descriptors and written through IModManager.</summary>
public static class ModSettings
{
    public static async Task WriteAsync(string modId, string key, JsonNode? value)
    {
        var current = AppServices.Mods.ReadSettings(modId);
        var fresh = new Dictionary<string, JsonNode?>();
        Flat.Flatten(key, value, fresh);
        var update = new Dictionary<string, JsonNode?>(fresh);
        // Shrunk arrays/objects: clear flat names that no longer exist
        foreach (var k in current.Keys)
            if ((k.StartsWith(key + ".") || k.StartsWith(key + "[")) && !fresh.ContainsKey(k)) update[k] = null;
        await AppServices.Mods.WriteSettingsAsync(modId, update);
    }

    public static StackPanel Form(ModInfo mod, bool advanced = false)
    {
        var panel = new StackPanel { Spacing = 2 };
        var values = AppServices.Mods.ReadSettings(mod.Id);
        foreach (var d in mod.Settings)
        {
            var key = d.Key;
            panel.Children.Add(FormBuilder.Field(d, Flat.Unflatten(key, values), v => _ = Ui.RunAsync("Save mod setting", () => WriteAsync(mod.Id, key, v)), advanced, key));
        }
        if (mod.Settings.Count == 0)
            panel.Children.Add(new TextBlock { Text = "This mod has no settings.", Style = (Style)Application.Current.Resources["TfSecondaryText"] });
        return panel;
    }
}
