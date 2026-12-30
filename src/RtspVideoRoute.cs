namespace V380Decoder.src;

internal enum RtspVideoRoute { Auto, H264, Mjpeg }

// A single confirmed format is pinned to each session.
internal enum RtspVideoSelection { Unselected, H264, H265, Jpeg, ConvertedH264 }
