using System.Collections.ObjectModel;
using Altlas.Gui.Models;

namespace Altlas.Gui.ViewModels;

/// <summary>
/// The transcript collection. A thin <see cref="ObservableCollection{T}"/> subclass so the
/// view can bind to it and future behaviour (virtualization hints, undo grouping) has a home.
/// All mutations happen on the UI thread (the service marshals via Dispatcher).
/// </summary>
public sealed class ChatItemCollection : ObservableCollection<ChatItem>
{
}
