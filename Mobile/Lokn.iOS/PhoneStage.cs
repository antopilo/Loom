using CoreGraphics;
using UIKit;

namespace Lokn.iOS;

/// <summary>Holds the Goo view and slides it as iOS's navigation does when a panel is pushed or popped, the screen left behind kept as a snapshot.</summary>
/// <remarks>
/// Core Animation moves the views in the render server, so the motion keeps the display's pace while Goo draws the new screen: a chat shown for the
/// first time takes Goo two display frames or more on the GPU at first, which turned a slide Goo drew itself into 30 frames per second. Goo draws each
/// screen at rest; the snapshot is the render server's copy of what was on screen, not a redraw.
/// </remarks>
internal sealed class PhoneStage : UIView
{
	/// <summary>Defines how long a push or pop takes, in seconds, as UIKit's navigation does.</summary>
	private const double Duration = 0.35;

	/// <summary>Defines how far the screen under a pushed one moves left, as a share of the width.</summary>
	private const double UnderShift = 0.3;

	/// <summary>Defines how dark the screen under a pushed one gets.</summary>
	private const double UnderDim = 0.12;

	/// <summary>Stores the Goo view the stage moves.</summary>
	private readonly GooView _goo;

	/// <summary>Stores the snapshot and shade of the current slide, removed when it ends.</summary>
	private (UIView Snapshot, UIView Shade)? _slide;

	/// <summary>Creates the stage around the Goo view, which fills it.</summary>
	/// <param name="goo">The Goo view.</param>
	internal PhoneStage( GooView goo )
	{
		_goo = goo;
		goo.AutoresizingMask = UIViewAutoresizing.FlexibleDimensions;
		AddSubview( goo );
	}

	/// <summary>Keeps the Goo view filling the stage, unless a slide is moving it.</summary>
	public override void LayoutSubviews()
	{
		base.LayoutSubviews();
		if ( _slide is null )
			_goo.Frame = Bounds;
	}

	/// <summary>Slides the screen Goo draws next in from the right over a snapshot of the current one, which moves left and darkens, as a push does.</summary>
	internal void Push() => Begin( isPush: true );

	/// <summary>Slides a snapshot of the current screen off to the right, uncovering the screen Goo draws next, as a pop does.</summary>
	internal void Pop() => Begin( isPush: false );

	/// <summary>Starts a push or pop: takes the snapshot, sets the start positions, and moves to the end once Goo has drawn the new screen.</summary>
	private void Begin( bool isPush )
	{
		End();
		var width = Bounds.Width;
		if ( width <= 0 || _goo.SnapshotView( false ) is not { } snapshot )
			return;

		snapshot.Frame = Bounds;
		snapshot.UserInteractionEnabled = false;
		var shade = new UIView( Bounds ) { BackgroundColor = UIColor.Black, Alpha = isPush ? 0 : (nfloat)UnderDim, UserInteractionEnabled = false };
		var under = CGAffineTransform.MakeTranslation( -(nfloat)(UnderShift * width), 0 );
		if ( isPush )
		{
			// The snapshot is the screen pushed under; Goo's view waits off screen to the right until the new screen is drawn.
			InsertSubviewBelow( snapshot, _goo );
			InsertSubviewBelow( shade, _goo );
			_goo.Transform = CGAffineTransform.MakeTranslation( width, 0 );
		}
		else
		{
			// The snapshot is the screen popped; Goo's view waits under it, shifted left and darkened.
			AddSubview( shade );
			AddSubview( snapshot );
			_goo.Transform = under;
		}
		var slide = (snapshot, shade);
		_slide = slide;
		_goo.AfterNextFrame( () =>
		{
			if ( _slide != slide )
				return;

			UIView.AnimateNotify( Duration, 0, 1, 0, UIViewAnimationOptions.AllowUserInteraction, () =>
			{
				_goo.Transform = CGAffineTransform.MakeIdentity();
				if ( isPush )
				{
					snapshot.Transform = under;
					shade.Alpha = (nfloat)UnderDim;
				}
				else
				{
					snapshot.Transform = CGAffineTransform.MakeTranslation( width, 0 );
					shade.Alpha = 0;
				}
			}, _ =>
			{
				if ( _slide == slide )
					End();
			} );
		} );
	}

	/// <summary>Ends the current slide at once: removes its snapshot and shade and puts the Goo view back in place.</summary>
	private void End()
	{
		if ( _slide is not { } slide )
			return;

		var (snapshot, shade) = slide;
		snapshot.RemoveFromSuperview();
		shade.RemoveFromSuperview();
		_goo.Layer.RemoveAllAnimations();
		_goo.Transform = CGAffineTransform.MakeIdentity();
		_goo.Frame = Bounds;
	}
}
