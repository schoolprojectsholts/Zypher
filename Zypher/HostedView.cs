using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Zypher
{
    // Knows the page that is on screen (the HomePage), so views that sit inside it
    // (the chat list on the left, the chat on the right) can open other pages and show messages.
    public static class AppNav
    {
        public static Page Page;
        public static INavigation Navigation => Page?.Navigation;
    }

    // The chat list and the chat used to be pages of their own. Now they are parts of the HomePage,
    // but they still need to open pages, ask questions and show menus like before.
    // This base class gives them the same Navigation / DisplayAlert / DisplayActionSheet they had as pages,
    // so the code inside them stays the same.
    public class HostedView : ContentView
    {
        protected new INavigation Navigation => AppNav.Navigation;

        protected Task<bool> DisplayAlert(string title, string message, string accept, string cancel) =>
            AppNav.Page.DisplayAlert(title, message, accept, cancel);

        protected Task DisplayAlert(string title, string message, string cancel) =>
            AppNav.Page.DisplayAlert(title, message, cancel);

        protected Task<string> DisplayActionSheet(string title, string cancel, string destruction, params string[] buttons) =>
            AppNav.Page.DisplayActionSheet(title, cancel, destruction, buttons);

        protected Task<string> DisplayPromptAsync(string title, string message, string accept = "OK", string cancel = "Cancel",
            string placeholder = null, int maxLength = -1) =>
            AppNav.Page.DisplayPromptAsync(title, message, accept, cancel, placeholder, maxLength);
    }
}