// Draws Loom's macOS app icon, loom.icns, from the mark in loom.svg: the light mark on a dark plate in the macOS icon grid
// (an 824-pixel rounded square in a 1024-pixel canvas), in the theme's colors (Core/Theme.cs).
// Run from the repository root after changing the mark: swift assets/brand/loom-icns.swift
import AppKit

let output = "assets/brand/loom.icns"
let iconset = NSTemporaryDirectory() + "loom.iconset"

func color( _ hex: UInt32 ) -> CGColor
{
	return CGColor( red: CGFloat( (hex >> 16) & 0xff ) / 255, green: CGFloat( (hex >> 8) & 0xff ) / 255, blue: CGFloat( hex & 0xff ) / 255, alpha: 1 )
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

func draw( size: Int ) -> Data
{
	let scale = CGFloat( size ) / 1024
	let context = CGContext( data: nil, width: size, height: size, bitsPerComponent: 8, bytesPerRow: 0,
		space: CGColorSpace( name: CGColorSpace.sRGB )!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue )!
	context.scaleBy( x: scale, y: scale )

	// The plate, with the soft shadow macOS icons carry.
	let plate = CGPath( roundedRect: CGRect( x: 100, y: 100, width: 824, height: 824 ), cornerWidth: 185, cornerHeight: 185, transform: nil )
	context.saveGState()
	context.setShadow( offset: CGSize( width: 0, height: -10 ), blur: 24, color: CGColor( red: 0, green: 0, blue: 0, alpha: 0.35 ) )
	context.addPath( plate )
	context.setFillColor( color( 0x262624 ) )
	context.fillPath()
	context.restoreGState()
	context.saveGState()
	context.addPath( plate )
	context.clip()
	let gradient = CGGradient( colorsSpace: nil, colors: [color( 0x2d2d29 ), color( 0x262624 )] as CFArray, locations: [0, 1] )!
	context.drawLinearGradient( gradient, start: CGPoint( x: 512, y: 924 ), end: CGPoint( x: 512, y: 100 ), options: [] )
	context.restoreGState()
	context.addPath( plate.copy( strokingWithWidth: 4, lineCap: .butt, lineJoin: .miter, miterLimit: 10 ) )
	context.setFillColor( color( 0x3b3b35 ) )
	context.fillPath()

	// The mark: the view box's 64 units span 680 pixels in the plate's middle, with the y axis turned to the SVG's.
	context.translateBy( x: 172, y: 852 )
	context.scaleBy( x: 680 / 64, y: -680 / 64 )
	context.setLineCap( .round )
	context.setStrokeColor( color( 0xe8e6e3 ) )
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

	return NSBitmapImageRep( cgImage: context.makeImage()! ).representation( using: .png, properties: [:] )!
}

try? FileManager.default.removeItem( atPath: iconset )
try! FileManager.default.createDirectory( atPath: iconset, withIntermediateDirectories: true )
for points in [16, 32, 128, 256, 512]
{
	try! draw( size: points ).write( to: URL( fileURLWithPath: "\(iconset)/icon_\(points)x\(points).png" ) )
	try! draw( size: points * 2 ).write( to: URL( fileURLWithPath: "\(iconset)/icon_\(points)x\(points)@2x.png" ) )
}

let iconutil = Process()
iconutil.executableURL = URL( fileURLWithPath: "/usr/bin/iconutil" )
iconutil.arguments = ["-c", "icns", iconset, "-o", output]
try! iconutil.run()
iconutil.waitUntilExit()
try? FileManager.default.removeItem( atPath: iconset )
print( iconutil.terminationStatus == 0 ? "ICNS OK: \(output)" : "ICNS FAILED" )
exit( iconutil.terminationStatus )
