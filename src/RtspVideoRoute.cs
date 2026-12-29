namespace V380Decoder.src;

internal enum RtspVideoRoute { Auto, H264, Mjpeg }

// The result is pinned to each RTSP session. "AnnexB" retains the pre-existing
// H264/H265 negotiation when the camera is not yet known, while JPEG and the
// shared conversion never enter that path.
internal enum RtspVideoSelection { AnnexB, H264, H265, Jpeg, ConvertedH264 }
