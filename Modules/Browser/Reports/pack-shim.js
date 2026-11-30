// Loom pack shim: a shared page carries its own files in its #loom-pack block, by their path under a virtual folder. This script serves them, so the page
// works from its link: fetch, XMLHttpRequest and workers get the files, elements that load a file get it, and linked pages and frames open packed the same way.
( () => {
	const data = document.getElementById( "loom-pack" );
	if ( window.__loomPack || !data )
		return;
	window.__loomPack = true;

	// A shared link follows its page: when Loom uploads a new version, every open copy reloads in place, keeping where the reader was.
	if ( location.protocol === "https:" && window.top === window )
	{
		const scroll = sessionStorage.getItem( "loom-scroll" );
		if ( scroll )
		{
			sessionStorage.removeItem( "loom-scroll" );
			addEventListener( "load", () => scrollTo( 0, +scroll ) );
		}
		const head = window.fetch;
		let version = null;
		const check = async () => {
			try
			{
				const answer = await head( location.href, { method: "HEAD", cache: "no-store" } );
				const next = answer.ok ? answer.headers.get( "etag" ) || answer.headers.get( "last-modified" ) : null;
				if ( version && next && next !== version )
				{
					sessionStorage.setItem( "loom-scroll", String( scrollY ) );
					location.reload();
					return;
				}
				version ||= next;
			}
			catch
			{
				// Offline for a moment: the next check tries again.
			}
		};
		check();
		setInterval( () => document.visibilityState === "visible" && check(), 10000 );
	}
	const shim = document.currentScript?.textContent ?? "";
	const files = JSON.parse( data.textContent );
	const origin = "https://loom.invalid";
	const folder = new URL( data.dataset.dir, origin );
	let here = "";
	try
	{
		here = new URL( ".", location.href ).href;
	}
	catch
	{
		// A packed page opened from a link has a blob: address, which has no folder.
	}
	const urls = new Map();
	const bytes = text => Uint8Array.from( atob( text ), c => c.charCodeAt( 0 ) );
	const specifier = /(\b(?:import|export)\b[^"';()]*?\bfrom\s*|\bimport\s*\(\s*|\bimport\s+)(["'])(\.{1,2}\/[^"']+|\/[^"'/][^"']*)\2/g;

	// Finds the packed file an address names, relative to a folder, and returns its key and fragment, or null for anything else.
	const locate = ( value, base = folder ) => {
		if ( value == null )
			return null;
		let text = String( value instanceof URL ? value.href : value ).trim();
		if ( !text || text.startsWith( "#" ) || /^(data|blob|javascript|mailto|about):/i.test( text ) )
			return null;
		if ( here && text.startsWith( here ) )
			text = text.slice( here.length );
		try
		{
			const url = new URL( text, base );
			// A local server's answer the pack took in, by its address; a cache-busting query asks for the same answer.
			for ( const address of [url.origin + url.pathname + url.search, url.origin + url.pathname] )
				if ( url.origin !== origin && address in files )
					return { key: address, hash: url.hash };
			const key = decodeURIComponent( url.pathname );
			return url.origin === origin && key in files ? { key, hash: url.hash } : null;
		}
		catch
		{
			return null;
		}
	};

	// Gives a packed file an address the browser loads; a page is packed first, so its own files work too.
	const open = key => {
		if ( !urls.has( key ) )
		{
			const [type, content] = files[key];
			const body = type === "text/html" ? pack( new TextDecoder().decode( bytes( content ) ), key.slice( 0, key.lastIndexOf( "/" ) + 1 ) ) : bytes( content );
			urls.set( key, URL.createObjectURL( new Blob( [body], { type } ) ) );
		}
		return urls.get( key );
	};
	const find = ( value, base ) => {
		const found = locate( value, base );
		return found ? open( found.key ) + found.hash : null;
	};

	// Packs a linked page or frame: its scripts load from the packed files, its modules import through the import map, and it serves the files itself.
	const pack = ( html, dir ) => {
		const page = new DOMParser().parseFromString( html, "text/html" );
		const base = new URL( dir, origin );
		for ( const script of page.querySelectorAll( "script[src]" ) )
		{
			const url = find( script.getAttribute( "src" ), base );
			if ( url )
				script.setAttribute( "src", url );
		}
		for ( const script of page.querySelectorAll( "script:not([src])" ) )
			script.textContent = script.textContent.replace( specifier, ( whole, head, quote, spec ) => {
				const found = locate( spec, base );
				return found ? head + quote + "loom-pack:" + found.key + quote : whole;
			} );
		const imports = {};
		for ( const [key, [type, content]] of Object.entries( files ) )
			if ( type === "text/javascript" )
				imports["loom-pack:" + key] = "data:text/javascript;base64," + content;
		const map = page.createElement( "script" );
		map.type = "importmap";
		map.textContent = JSON.stringify( { imports } );
		const carried = page.createElement( "script" );
		carried.type = "application/json";
		carried.id = "loom-pack";
		carried.dataset.dir = dir;
		carried.textContent = data.textContent;
		const serve = page.createElement( "script" );
		serve.textContent = shim;
		page.head.prepend( map, carried, serve );
		return "<!doctype html>" + page.documentElement.outerHTML;
	};

	// Elements: addresses set from script, in markup added later, or in srcset point at the packed files.
	const loads = ["src", "poster", "data"];
	const fix = element => {
		for ( const name of loads.concat( element instanceof HTMLLinkElement ? ["href"] : [] ) )
		{
			const url = element.hasAttribute( name ) && find( element.getAttribute( name ) );
			if ( url )
				setAttribute.call( element, name, url );
		}
		const set = element.getAttribute( "srcset" );
		if ( set )
		{
			const next = set.split( "," ).map( part => {
				const [url, ...size] = part.trim().split( /\s+/ );
				return [find( url ) ?? url, ...size].join( " " );
			} ).join( ", " );
			if ( next !== set )
				setAttribute.call( element, "srcset", next );
		}
	};
	const setAttribute = Element.prototype.setAttribute;
	Element.prototype.setAttribute = function ( name, value ) {
		const lower = String( name ).toLowerCase();
		const loadsFile = loads.includes( lower ) || lower === "href" && this instanceof HTMLLinkElement;
		return setAttribute.call( this, name, loadsFile ? find( value ) ?? value : value );
	};
	for ( const [type, name] of [[HTMLScriptElement, "src"], [HTMLImageElement, "src"], [HTMLMediaElement, "src"], [HTMLSourceElement, "src"], [HTMLIFrameElement, "src"],
		[HTMLEmbedElement, "src"], [HTMLLinkElement, "href"], [HTMLObjectElement, "data"], [HTMLVideoElement, "poster"]] )
	{
		const property = Object.getOwnPropertyDescriptor( type.prototype, name );
		if ( property?.set )
			Object.defineProperty( type.prototype, name, { ...property, set( value ) { property.set.call( this, find( value ) ?? value ); } } );
	}
	new MutationObserver( records => {
		for ( const record of records )
		{
			if ( record.type === "attributes" )
			{
				fix( record.target );
				continue;
			}
			for ( const node of record.addedNodes )
			{
				if ( !( node instanceof Element ) )
					continue;
				fix( node );
				for ( const child of node.querySelectorAll( "[src], [srcset], [poster], object[data], link[href]" ) )
					fix( child );
			}
		}
	} ).observe( document, { childList: true, subtree: true, attributes: true, attributeFilter: ["src", "srcset", "poster", "data", "href"] } );

	// Requests and workers.
	const request = window.fetch;
	window.fetch = function ( input, init ) {
		const url = find( input instanceof Request ? input.url : input );
		return request.call( this, url ? ( input instanceof Request ? new Request( url, input ) : url ) : input, init );
	};
	const openRequest = XMLHttpRequest.prototype.open;
	XMLHttpRequest.prototype.open = function ( method, url, ...rest ) {
		return openRequest.call( this, method, find( url ) ?? url, ...rest );
	};
	if ( window.Worker )
		window.Worker = class extends window.Worker {
			constructor( url, options ) {
				super( find( url ) ?? url, options );
			}
		};

	// Links to the page's other pages open them packed.
	document.addEventListener( "click", event => {
		const link = event.target instanceof Element ? event.target.closest( "a[href]" ) : null;
		if ( !link || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey )
			return;
		const url = find( link.getAttribute( "href" ) );
		if ( !url )
			return;
		event.preventDefault();
		if ( link.target === "_blank" )
			window.open( url );
		else
			location.href = url;
	} );
} )();
