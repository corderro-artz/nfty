# Why nfty never resizes your art

Import an image that is not the Recipe's canvas size and nfty refuses it. It does not offer to
scale it, and there is no setting to make it.

## Scaling pixel art destroys it

Pixel art is made of decisions about individual pixels. Every scaling algorithm either blends pixels
together -- which turns crisp edges into mush -- or duplicates them unevenly, which turns a straight
line into a staircase with one step twice as tall as the others.

Neither is your art. Both look like a mistake, and once it is in the collection it is in every asset.

So nfty refuses, and tells you the size it wanted. Re-export at the right size and the result is
exactly what you drew.

## The rule runs all the way through

nfty keeps authored and cooked pixels at the Recipe's canvas size:

- **The editor** draws whole pixels. There is no soft brush.
- **Every preview and thumbnail** scales with nearest-neighbour, so a 64x64 drawing shown at 400
  pixels is a grid of crisp squares, not a blurry one.
- **The canvas** shows your art at whatever zoom you like without ever inventing a pixel.
- **The output** is composited pixel for pixel.

The viewer can also export an intentional 2x, 4x or 8x copy. That repeats source pixels with
nearest-neighbor scaling; it does not change the book or silently resize its art.

If an image looks blurry, check its source pixels, display scale and partial transparency -- see
[Use soft edges](../app/color-and-transparency.md#use-soft-edges-partial-transparency).

## One canvas size per recipe

Every drawing in a Recipe shares one size, and every import is checked against it. That is what
makes compositing exact: layers line up because they cannot do anything else.

The CookBook holds the default canvas, fixed when you create the book. A Recipe uses it unless it
states a canvas of its own, so one collection can mix sizes, for example a 32x32 pet beside a 64x64
boss. Either way the size is fixed while the Recipe holds art. Changing it would mean rescaling
every variant, which is the thing this whole page is about not doing; nfty lets you change a
Recipe's canvas only while it holds no art. See
the [FAQ](../help/faq.md).
