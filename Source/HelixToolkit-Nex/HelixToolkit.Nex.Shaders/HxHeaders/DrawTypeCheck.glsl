// Draw types must match the enum values in DrawStreamVariants
#define DRAW_TYPE_HITABLE (1 << 2)
// Must match DrawTypeFlags.NoShadowCast in C#. Not a stream variant: it does not affect stream placement.
#define DRAW_TYPE_NO_SHADOW_CAST (1u << 16)
// Must match DrawTypeFlags.NoClip in C#.
#define DRAW_TYPE_NO_CLIP (1u << 17)

bool isHitable(uint drawType) {
    return (drawType & DRAW_TYPE_HITABLE) != 0;
}

bool castsShadow(uint drawType) {
    return (drawType & DRAW_TYPE_NO_SHADOW_CAST) == 0u;
}

bool isClipped(uint drawType) {
    return (drawType & DRAW_TYPE_NO_CLIP) == 0u;
}
