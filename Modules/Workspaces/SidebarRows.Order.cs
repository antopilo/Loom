using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Workspaces;

/// <summary>Describes a row's place among rows the user reorders by dragging, such as a project's tasks.</summary>
/// <param name="Group">The rows it moves among, such as a project's unpinned tasks; rows of other groups do not drop on it.</param>
/// <param name="Index">Its place among the group's rows as shown, top first.</param>
/// <param name="MoveHere">Moves a dropped row of the group to this row's place, the rows between shifting toward where it was.</param>
/// <param name="JoinHere">Joins a row of the group dropped onto the middle of this one, such as a chat shown beside this one; null for a row that
/// takes no row onto it.</param>
/// <param name="IsHeading">Whether the row heads rows of its own, such as a project's heading over its chats: the others then stay in place while one
/// is dragged, as the rows between them would not slide with them, and the heading whose place it takes is outlined instead.</param>
public sealed record RowOrder( string Group, int Index, Action<Guid> MoveHere, Action<Guid>? JoinHere = null, bool IsHeading = false );

/// <summary>Lets the user drag rows to another place among their group's rows: the dragged row follows the pointer up and down, and the rows it
/// passes slide aside to open the place it lands in.</summary>
public sealed partial class SidebarRows
{
	/// <summary>Defines how long a row takes to slide aside for the dragged row, in milliseconds.</summary>
	private const double MakeRoomMs = 160;

	/// <summary>Defines how much the dragged row grows while it is held.</summary>
	private const double LiftScale = 1.02;

	/// <summary>Holds the drag in progress, or null while no row is dragged.</summary>
	private readonly State<RowDragState?> _drag = new( null );

	/// <summary>Stores the pointer height of the latest primary press on a row, in window coordinates, where a drag that follows began.</summary>
	private double? _pressY;

	/// <summary>Holds the place of each reorderable row from the latest build, by row.</summary>
	private readonly Dictionary<Guid, RowOrder> _orders = [];

	/// <summary>Builds the drag that starts on a row's main button, carrying the row to another place in its group, or, given
	/// <paramref name="openAt"/>, onto a pane to open there.</summary>
	/// <param name="id">The row.</param>
	/// <param name="order">The row's place among its group's rows.</param>
	/// <param name="openAt">Shows the row's panel against a pane it is dropped on, or null for a row that opens no panel.</param>
	public DragSource BuildRowDrag( Guid id, RowOrder order, Action<Guid, PanelPlacement>? openAt = null ) => new( start =>
	{
		// The drag starts a few pixels after the press; measuring from the press keeps the row under the pointer where it was grabbed.
		context.Run( () => _drag.Value = StartDrag( id, order, _pressY ?? start.WindowPosition.Y ) );
		return new DragData( new RowDrag( this, order.Group, id, order.Index, openAt ), DragEffect.Move );
	}, _ => context.Run( () => _drag.Value = null ) );

	/// <summary>Gets the row being dragged and the row it joins if dropped now, or null; reading it in a build rebuilds as the pointer moves, so the
	/// joined row can show itself merged while the drag hovers it.</summary>
	public (Guid Dragged, Guid Onto)? JoinPreview => _drag.Value is { Onto: { } onto } drag ? (drag.Id, onto) : null;

	/// <summary>Builds what a row does with a row of its group dragged over it, the dragged row itself included, since it stays under the pointer:
	/// it follows the pointer, and a drop moves the dragged row to the place it shows.</summary>
	private DropTarget BuildRowDrop( RowOrder order ) => new(
		drop => drop.Data.Value is RowDrag dragged && dragged.Owner == this && dragged.Group == order.Group ? DragEffect.Move : DragEffect.None,
		drop => context.Run( () => UpdateDrop( drop ) ) );

	/// <summary>Builds what the whole list does with one of its rows dragged over it, between the rows of the row's group too: the same as those rows do.</summary>
	private DropTarget BuildListDrop() => new(
		drop => drop.Data.Value is RowDrag dragged && dragged.Owner == this ? DragEffect.Move : DragEffect.None,
		drop => context.Run( () => UpdateDrop( drop ) ) );

	/// <summary>Records where every row of the dragged row's group sits, so the place it lands can be found from the pointer alone.</summary>
	private RowDragState? StartDrag( Guid id, RowOrder order, double pointerY )
	{
		var rows = new List<(Guid Id, int Index, double Center)>();
		var height = 0.0;
		foreach ( var (rowId, rowOrder) in _orders )
		{
			if ( rowOrder.Group != order.Group || !_rows.TryGetValue( rowId, out var handle ) || !handle.IsMounted )
				continue;
			var box = handle.BorderBox;
			rows.Add( (rowId, rowOrder.Index, box.Y + box.Height / 2) );
			if ( rowId == id )
				height = box.Height;
		}
		if ( height <= 0 )
			return null;
		rows.Sort( ( a, b ) => a.Index.CompareTo( b.Index ) );
		return new( id, order.Group, order.Index, pointerY, pointerY, height + RowGap, order.Index, rows );
	}

	/// <summary>Follows the pointer: moves the dragged row and finds the place it lands, the last row whose middle it passed; a drop moves it there.</summary>
	private void UpdateDrop( DragEvent drop )
	{
		if ( drop.Data.Value is not RowDrag dragged || _drag.Value is not { } drag || drag.Id != dragged.Id )
			return;

		switch ( drop.Kind )
		{
			case DragEventKind.Enter or DragEventKind.Move:
			{
				var pointerY = drop.WindowPosition.Y;
				var (target, onto) = ComputeTarget( drag, pointerY );
				if ( pointerY != drag.PointerY || target != drag.Target || onto != drag.Onto )
					_drag.Value = drag with { PointerY = pointerY, Target = target, Onto = onto };
				break;
			}
			case DragEventKind.Drop:
			{
				_drag.Value = null;
				if ( drag.Onto is { } ontoId && _orders.TryGetValue( ontoId, out var ontoOrder ) && ontoOrder.JoinHere is { } join )
					join( drag.Id );
				else if ( drag.Target != drag.Index && drag.Rows.FirstOrDefault( row => row.Index == drag.Target ).Id is var targetId && _orders.TryGetValue( targetId, out var targetOrder ) )
					targetOrder.MoveHere( drag.Id );
				break;
			}
		}
	}

	/// <summary>Finds where the dragged row lands: onto a row that takes rows when its middle is over that row's middle, else below every row whose
	/// middle it passed going down, or above every one it passed going up.</summary>
	private (int Target, Guid? Onto) ComputeTarget( RowDragState drag, double pointerY )
	{
		var self = drag.Rows.FirstOrDefault( row => row.Id == drag.Id );
		var center = self.Center + ClampOffset( drag, pointerY - drag.StartY );
		foreach ( var row in drag.Rows )
		{
			if ( row.Id != drag.Id && Math.Abs( center - row.Center ) < drag.Slot * OntoBand && _orders.TryGetValue( row.Id, out var order ) && order.JoinHere is not null )
				return (drag.Index, row.Id);
		}
		var target = drag.Index;
		foreach ( var row in drag.Rows )
		{
			if ( row.Index > drag.Index && center > row.Center )
				target = Math.Max( target, row.Index );
			else if ( row.Index < drag.Index && center < row.Center )
				target = Math.Min( target, row.Index );
		}
		return (target, null);
	}

	/// <summary>Defines how close, as a share of a row's place, the dragged row's middle comes to another's for a drop onto it rather than beside it.</summary>
	private const double OntoBand = 0.25;

	/// <summary>Keeps the dragged row's offset within its group, from half a place above its first row to half a place below its last, so its middle can pass
	/// theirs, out of the band that would join it to them, and take the first or the last place.</summary>
	private static double ClampOffset( RowDragState drag, double offset )
	{
		var self = drag.Rows.FirstOrDefault( row => row.Id == drag.Id ).Center;
		return Math.Clamp( offset, drag.Rows[0].Center - self - drag.Slot / 2, drag.Rows[^1].Center - self + drag.Slot / 2 );
	}

	/// <summary>Moves a reorderable row while a row of its group is dragged: the dragged row follows the pointer, held above the others, and each row
	/// between its old place and the new one slides aside by one row; rows snap back without motion once the drag ends, as the list then shows the new order.</summary>
	private void ApplyDrag( Row row, Guid id, RowOrder order )
	{
		_orders[id] = order;
		if ( _drag.Value is not { } drag || drag.Group != order.Group )
			return;

		if ( id == drag.Id )
		{
			row.Transform = new Transform { TranslateY = ClampOffset( drag, drag.PointerY - drag.StartY ), Scale = drag.Onto is null ? LiftScale : 0.92 };
			row.ZIndex = 1;
			row.BackgroundColor = Theme.Current.Hover;
			row.BoxShadow = new BoxShadow { OffsetY = 4, Blur = 12, Color = Color.Black.WithOpacity( 0.35 ) };
			// Over a row it would join, the dragged row melts into that row's merged preview instead of covering it.
			row.Opacity = drag.Onto is null ? 1 : 0;
			row.TransitionDuration = TimeSpan.FromMilliseconds( MakeRoomMs );
			row.TransitionEasing = Easing.EaseOut;
			row.TransitionProperties = [TransitionProperty.Opacity];
			return;
		}

		// The row it would join draws its own merged preview through JoinPreview, so it stays in place.
		if ( drag.Onto == id )
			return;
		if ( order.IsHeading )
		{
			if ( order.Index == drag.Target && drag.Target != drag.Index )
			{
				row.BorderWidth = Theme.Current.BorderWidth;
				row.BorderColor = Theme.Current.Accent;
			}
			return;
		}
		// While it joins another row, every row keeps its place: closing the dragged row's gap moved the joined row out from under the pointer and
		// slid the next row over it.
		var shift = drag.Onto is not null ? 0
			: order.Index > drag.Index && order.Index <= drag.Target ? -drag.Slot
			: order.Index < drag.Index && order.Index >= drag.Target ? drag.Slot
			: 0;
		row.Transform = new Transform { TranslateY = shift };
		row.TransitionDuration = TimeSpan.FromMilliseconds( MakeRoomMs );
		row.TransitionEasing = Easing.EaseOut;
		row.TransitionProperties = [TransitionProperty.Transform];
	}

	/// <summary>Holds a drag in progress.</summary>
	/// <param name="Id">The dragged row.</param>
	/// <param name="Group">Its group.</param>
	/// <param name="Index">Its place when the drag started.</param>
	/// <param name="StartY">The pointer's height in the window when the drag started.</param>
	/// <param name="PointerY">The pointer's latest height in the window.</param>
	/// <param name="Slot">The height of one row's place: the dragged row's height and the gap after it.</param>
	/// <param name="Target">The place it lands if dropped now.</param>
	/// <param name="Rows">Each row of the group with its place and the middle of its box when the drag started, top first.</param>
	/// <param name="Onto">The row it joins if dropped now, or null.</param>
	private sealed record RowDragState( Guid Id, string Group, int Index, double StartY, double PointerY, double Slot, int Target, IReadOnlyList<(Guid Id, int Index, double Center)> Rows, Guid? Onto = null );

	/// <summary>Identifies a row being dragged among its group's rows.</summary>
	/// <param name="Owner">The sidebar view that started the drag; another view's rows do not take it.</param>
	/// <param name="Group">The rows it moves among.</param>
	/// <param name="Id">The row.</param>
	/// <param name="Index">Its place among the group's rows when the drag started.</param>
	/// <param name="OpenAt">Shows the row's panel against a pane it is dropped on, or null.</param>
	private sealed record RowDrag( SidebarRows Owner, string Group, Guid Id, int Index, Action<Guid, PanelPlacement>? OpenAt ) : IPanelDrop
	{
		/// <inheritdoc/>
		public bool CanDrop => OpenAt is not null;

		/// <inheritdoc/>
		/// <remarks>The shell calls it on the UI thread, where the drop arrives.</remarks>
		public void Drop( Guid paneId, PanelPlacement placement ) => OpenAt?.Invoke( paneId, placement );
	}

	/// <summary>Builds the drag of an item that opens a panel, such as a tool's icon: dropped on a pane, it shows its panel against that pane, with the
	/// shell's preview of where.</summary>
	/// <param name="canDrop">Whether the item can open its panel now; one that cannot is refused over panes.</param>
	/// <param name="openAt">Shows the item's panel against the pane it is dropped on.</param>
	public static DragSource BuildPanelDrag( Func<bool> canDrop, Action<Guid, PanelPlacement> openAt ) =>
		new( _ => new DragData( new PanelDrag( canDrop, openAt ), DragEffect.Move ), _ => { } );

	/// <summary>Identifies an item dragged to open its panel on a pane.</summary>
	/// <param name="IsAllowed">Whether it can open its panel now.</param>
	/// <param name="OpenAt">Shows its panel against a pane.</param>
	private sealed record PanelDrag( Func<bool> IsAllowed, Action<Guid, PanelPlacement> OpenAt ) : IPanelDrop
	{
		/// <inheritdoc/>
		public bool CanDrop => IsAllowed();

		/// <inheritdoc/>
		/// <remarks>The shell calls it on the UI thread, where the drop arrives.</remarks>
		public void Drop( Guid paneId, PanelPlacement placement ) => OpenAt( paneId, placement );
	}
}
