#!/usr/bin/env bash
# ==============================================================
# 合成「进程内探测 (ContainerHeaderProbe) vs ffprobe」一致性验证样本
#
# 目标：回答「进程内探测的覆盖率与正确性到底是多少」——方案 A 里
#       「媒体探测进程内化」这一项能否成立，取决于这个数字。
#
# 设计要点（每一条都是踩过坑才定下来的）：
#
#  1. 旋转元数据必须用 `-display_rotation:v:0 <deg>` 且**放在 -i 之前**
#     （它是输入选项）。放在输出侧会报
#     "cannot be applied to output url ... Move this option before the file"。
#
#  2. 必须同时给 `-noautorotate`。否则 ffmpeg 会把源按角度真正转置后再编码，
#     于是 width/height 变成 480x640 而 rotation 消失 —— 编码尺寸本身被改了，
#     就无法验证「读元数据」这条路径是否正确。
#
#  3. 不要用 `-metadata:s:v:0 rotate=N`。实测它在本机 ffmpeg 8.0.1 上**不产生**
#     任何 rotate tag 也不产生 display matrix（ffprobe 完全读不到角度），
#     会导致所有样本 rotation 恒为 0，验证形同虚设。
#
#  4. 两阶段生成：先编一个 10s 的「底片」（h264 / vp8 / mpeg4，各容器能装的
#     编码不同），再用 `-c copy` + `-display_rotation` 复用到
#     mp4 / mov / mkv / webm / avi。这样同一份码流在不同容器里只有容器头不同，
#     差异全部来自容器解析 —— 正是我们要测的东西。
#
# 已知预期（写在这里，好让结果表里出现偏差时一眼看出是 bug 还是预期）：
#   · MP4/MOV：rotation 写在 tkhd display matrix，ffprobe 与进程内探测都应读到
#   · MKV/WebM：Matroska 部分版本用 Projection 元素；若 ffmpeg 写的是
#     display 尺寸而非角度，进程内探测可能读到 0 —— 这是要量化的回落来源
#   · AVI：RIFF 没有标准旋转位置，预期两者都是 0
# ==============================================================
set -u
FFMPEG=${FFMPEG:-ffmpeg}
OUT=samples
rm -rf "$OUT"; mkdir -p "$OUT"

# ---------------------------------------------------------------- 底片
# 10 秒、-g 1（每帧都是关键帧，复制/截断都安全）、三种编码
BASE_H264=$(mktemp -d)/h264.mp4
BASE_VP8=$(dirname "$BASE_H264")/vp8.webm
BASE_MPEG4=$(dirname "$BASE_H264")/mpeg4.avi

encode_base() {
    local size=$1
    ffmpeg -y -loglevel error -f lavfi -i "testsrc=size=${size}:rate=1:duration=10" \
        -c:v libx264 -pix_fmt yuv420p -g 1 "${BASE_H264%.*}_${size}.mp4" 2>&1 | head -2
    ffmpeg -y -loglevel error -f lavfi -i "testsrc=size=${size}:rate=1:duration=10" \
        -c:v libvpx -b:v 300k -g 1 "${BASE_VP8%.*}_${size}.webm" 2>&1 | head -2
    ffmpeg -y -loglevel error -f lavfi -i "testsrc=size=${size}:rate=1:duration=10" \
        -c:v mpeg4 -g 1 "${BASE_MPEG4%.*}_${size}.avi" 2>&1 | head -2
}

SIZES="1920x1080 1080x1920 1280x720 640x480"
for size in $SIZES; do
    encode_base "$size"
done

# ---------------------------------------------------------------- 复用到 5 种容器 × 4 个角度
for size in $SIZES; do
    src_h264="${BASE_H264%.*}_${size}.mp4"
    src_vp8="${BASE_VP8%.*}_${size}.webm"
    src_mpeg4="${BASE_MPEG4%.*}_${size}.avi"

    for rot in 0 90 180 270; do
        # mp4 / mov / mkv 装 h264
        for ext in mp4 mov mkv; do
            ffmpeg -y -loglevel error -noautorotate -display_rotation:v:0 "$rot" \
                -i "$src_h264" -c copy -t 1 \
                "$OUT/s_${size}_r${rot}.${ext}" 2>&1 | head -2
        done
        # webm 装 vp8
        ffmpeg -y -loglevel error -noautorotate -display_rotation:v:0 "$rot" \
            -i "$src_vp8" -c copy -t 1 \
            "$OUT/s_${size}_r${rot}.webm" 2>&1 | head -2
        # avi 装 mpeg4
        ffmpeg -y -loglevel error -noautorotate -display_rotation:v:0 "$rot" \
            -i "$src_mpeg4" -c copy -t 1 \
            "$OUT/s_${size}_r${rot}.avi" 2>&1 | head -2
    done
done

# ---------------------------------------------------------------- 特殊形态
spec="$OUT/_special"; mkdir -p "$spec"
# 空文件 / 纯文本 / 截断的 mp4 —— 进程内探测必须安全返回 false，不能抛
: > "$spec/empty.mp4"
printf 'this is not a video at all\n' > "$spec/text.mp4"
head -c 2000 "$src_h264" > "$spec/truncated.mp4"
# 大尺寸（4K）：验证 16.16 定点宽度解析不溢出
ffmpeg -y -loglevel error -f lavfi -i "testsrc=size=3840x2160:rate=1:duration=1" \
    -c:v libx264 -pix_fmt yuv420p -g 1 "$spec/uhd_3840x2160.mp4" 2>&1 | head -2

echo "生成 $(find "$OUT" -type f | wc -l) 个样本 -> $OUT"
