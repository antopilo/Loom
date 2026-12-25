// Draws Loom for iPhone's app icon from the mark in loom.svg, as loom-icns.swift draws the Mac's: the light mark on the dark plate's gradient, in the
// theme's colors (Core/Theme.cs). iOS masks the corners itself, so the plate fills the whole 1024-pixel square and the mark keeps its size on the Mac
// plate. The dark and tinted appearances are the mark alone on a clear background, which iOS fills with its own dark or tinted backdrop.
// Run from the repository root after changing the mark: swift assets/brand/loom-ios.swift
import AppKit

let output = "Mobile/Lokn.iOS/Assets.xcassets/AppIcon.appiconset"

func color( _ hex: UInt32, alpha: CGFloat = 1 ) -> CGColor
{
	return CGColor( red: CGFloat( (hex >> 16) & 0xff ) / 255, green: CGFloat( (hex >> 8) & 0xff ) / 255, blue: CGFloat( hex & 0xff ) / 255, alpha: alpha )
}

// The wave of loom.svg in its 64-unit view box: M8 36 C16 22 24 46 32 32 S48 18 56 28.
func wave() -> CGPath
{
	let path = CGMutablePath()
	path.move( to: CGPoint( x: 8, y: 36 ) )
	path.addCurve( to: CGPoint( x: 32, y: 32 ), control1: CGPoint( x: 16, y: 22 ), control2: CGPoint( x: 24, y: 46 ) )
	path.addCurve( to: CGPoint( x: 56, y: 28 ), control1: CGPoint( x: 40, y: 18 ), control2: CGPoint( x: 48, y: 18 ) )
	return path
}

enum Appearance
{
	case any, dark, tinted
}

func draw( _ appearance: Appearance ) -> Data
{
	let size = 1024
	let context = CGContext( data: nil, width: size, height: size, bitsPerComponent: 8, bytesPerRow: 0,
		space: CGColorSpace( name: CGColorSpace.sRGB )!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue )!

	// The plate, opaque as iOS requires of the default icon.
	if appearance == .any
	{
		let gradient = CGGradient( colorsSpace: nil, colors: [color( 0x2d2d29 ), color( 0x262624 )] as CFArray, locations: [0, 1] )!
		context.drawLinearGradient( gradient, start: CGPoint( x: 512, y: 1024 ), end: CGPoint( x: 512, y: 0 ), options: [] )
	}

	// The mark: the view box's 64 units span 845 pixels (680 on the Mac's 824-pixel plate), with the y axis turned to the SVG's.
	let span: CGFloat = 845
	context.translateBy( x: ( 1024 - span ) / 2, y: ( 1024 + span ) / 2 )
	context.scaleBy( x: span / 64, y: -span / 64 )
	context.setLineCap( .round )
	// A tinted icon is drawn in grays that iOS tints; the mark is its brightest part.
	context.setStrokeColor( appearance == .tinted ? color( 0xffffff ) : color( 0xe8e6e3 ) )
	context.beginTransparencyLayer( auxiliaryInfo: nil )
	context.setLineWidth( 6 )
	context.addEllipse( in: CGRect( x: 12, y: 12, width: 40, height: 40 ) )
	context.strokePath()
	// The gap the wave cuts through the ring, as the SVG's mask does.
	context.setBlendMode( .clear )
	context.setLineWidth( 14 )
	context.addPath( wave() )
	context.strokePath()
	context.endTransparencyLayer()
	context.setBlendMode( .normal )
	context.setLineWidth( 6 )
	context.addPath( wave() )
	context.strokePath()

	var image = context.makeImage()!
	// The default icon carries no alpha channel at all, so iOS never shows a placeholder for it.
	if appearance == .any
	{
		let opaque = CGContext( data: nil, width: size, height: size, bitsPerComponent: 8, bytesPerRow: 0,
			space: CGColorSpace( name: CGColorSpace.sRGB )!, bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue )!
		opaque.draw( image, in: CGRect( x: 0, y: 0, width: size, height: size ) )
		image = opaque.makeImage()!
	}
	return NSBitmapImageRep( cgImage: image ).representation( using: .png, properties: [:] )!
}

let contents = """
{
  "images" : [
    {
      "filename" : "icon.png",
      "idiom" : "universal",
      "platform" : "ios",
      "size" : "1024x1024"
    },
    {
      "appearances" : [
        {
          "appearance" : "luminosity",
          "value" : "dark"
        }
      ],
      "filename" : "icon-dark.png",
      "idiom" : "universal",
      "platform" : "ios",
      "size" : "1024x1024"
    },
    {
      "appearances" : [
        {
          "appearance" : "luminosity",
          "value" : "tinted"
        }
      ],
      "filename" : "icon-tinted.png",
      "idiom" : "universal",
      "platform" : "ios",
      "size" : "1024x1024"
    }
  ],
  "info" : {
    "author" : "xcode",
    "version" : 1
  }
}

"""

try! FileManager.default.createDirectory( atPath: output, withIntermediateDirectories: true )
try! draw( .any ).write( to: URL( fileURLWithPath: "\(output)/icon.png" ) )
try! draw( .dark ).write( to: URL( fileURLWithPath: "\(output)/icon-dark.png" ) )
try! draw( .tinted ).write( to: URL( fileURLWithPath: "\(output)/icon-tinted.png" ) )
try! contents.write( toFile: "\(output)/Contents.json", atomically: true, encoding: .utf8 )
try! "{\n  \"info\" : {\n    \"author\" : \"xcode\",\n    \"version\" : 1\n  }\n}\n".write( toFile: "Mobile/Lokn.iOS/Assets.xcassets/Contents.json", atomically: true, encoding: .utf8 )
print( "ICON OK: \(output)" )
