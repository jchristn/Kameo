namespace Kameo.Desktop
{
    using System;
    using System.Collections.Generic;
    using Avalonia.Controls;
    using Kameo.Core;

    /// <summary>The Help items shared by the tray and the manager's menu bar, in the same order on both.</summary>
    internal static class HelpMenu
    {
        /// <summary>Builds the Help submenu: project links, the Discord server, the data folder, and optionally About.</summary>
        /// <param name="open">Opens a URL or folder.</param>
        /// <param name="dataFolder">The Kameo data directory.</param>
        /// <param name="about">Shows About, or null where another menu already offers it.</param>
        /// <returns>The Help submenu item.</returns>
        internal static NativeMenuItem Create(Action<string> open, string dataFolder, Action? about)
        {
            List<NativeMenuItemBase> items = new List<NativeMenuItemBase>
            {
                NativeMenus.Item("Kameo on GitHub", () => open(ProductInfo.RepositoryUrl)),
                NativeMenus.Item("Changelog", () => open(ProductInfo.ChangelogUrl)),
                NativeMenus.Item("Report an Issue...", () => open(ProductInfo.IssuesUrl)),
                NativeMenus.Item("Join the Discord Server", () => open(ProductInfo.DiscordUrl)),
                new NativeMenuItemSeparator(),
                NativeMenus.Item("Open Data Folder", () => open(dataFolder))
            };
            if (about != null)
            {
                items.Add(new NativeMenuItemSeparator());
                items.Add(NativeMenus.Item("About Kameo", about));
            }
            return NativeMenus.Submenu("Help", items.ToArray());
        }
    }
}
