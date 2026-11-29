using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Zypher
{
    // Knows the page that is on screen (the HomePage), so the views inside it
    // (the chat list on the left, the chat on the right) can open other pages and show messages.
    public static class AppNav
    {
        public static Page Page;

        public static INavigation Navigation
        {
            get
            {
                if (Page == null)
                    return null;
                return Page.Navigation;
            }
        }
    }

    // The chat list and the chat used to be pages of their own. Now they are parts of the HomePage,
    // but they still need to open pages and show messages like before.
    // This base class gives them the same Navigation and DisplayAlert they had as pages.
    // ("new" hides the Navigation that ContentView already has, and gives the HomePage's one instead.)
    public class HostedView : ContentView
    {
        protected new INavigation Navigation
        {
            get { return AppNav.Navigation; }
        }

        protected Task<bool> DisplayAlert(string title, string message, string accept, string cancel)
        {
            return AppNav.Page.DisplayAlert(title, message, accept, cancel);
        }

        protected Task DisplayAlert(string title, string message, string cancel)
        {
            return AppNav.Page.DisplayAlert(title, message, cancel);
        }
    }
}
