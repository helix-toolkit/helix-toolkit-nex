# YUV Textures

Plays a generated video from three textures: the RGB source, `Format.YUV_NV12` and `Format.YUV_420p`. All three should look the same.

![RGB, NV12 and planar 4:2:0](Screenshots/YuvTexture.png)

YUV textures are sampled through `kSamplerYUV` (set 0, binding 3), which converts BT.709 narrow range to RGB. Vulkan requires a constant index for these samplers, so the texture index is a specialization constant and every YUV texture has its own pipeline.
