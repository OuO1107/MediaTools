use super::model::*;
use crate::ProcessingError;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::{HashSet, VecDeque};

const CONTACT_TOLERANCE: f64 = 0.75;

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ValidateRequest {
    #[serde(default)]
    photos: Vec<Option<Photo>>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ValidateResponse {
    is_compatible: bool,
    can_horizontal: bool,
    can_vertical: bool,
    default_orientation: i32,
    incompatible_photo_ids: Vec<String>,
    message: String,
}

pub(crate) fn validate(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ValidateRequest = parse(payload)?;
    let response = if request.photos.is_empty() {
        ValidateResponse {
            is_compatible: false,
            can_horizontal: false,
            can_vertical: false,
            default_orientation: 0,
            incompatible_photo_ids: vec![],
            message: "请先导入照片。".to_owned(),
        }
    } else {
        let invalid: Vec<String> = request
            .photos
            .iter()
            .filter_map(|item| match item {
                None => Some(String::new()),
                Some(photo) if photo.pixel_width <= 0 || photo.pixel_height <= 0 => Some(photo.id.clone()),
                _ => None,
            })
            .collect();
        if invalid.is_empty() {
            ValidateResponse {
                is_compatible: true,
                can_horizontal: true,
                can_vertical: true,
                default_orientation: 0,
                incompatible_photo_ids: vec![],
                message: String::new(),
            }
        } else {
            ValidateResponse {
                is_compatible: false,
                can_horizontal: false,
                can_vertical: false,
                default_orientation: 0,
                incompatible_photo_ids: invalid,
                message: "有照片无法读取尺寸，请检查文件后重试。".to_owned(),
            }
        }
    };
    value(response)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct GridRequest {
    count: i32,
    rows: i32,
    columns: i32,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct GridResponse {
    rows: i32,
    columns: i32,
}

pub(crate) fn resolve_grid_impl(count: i32, mut rows: i32, mut columns: i32) -> (i32, i32) {
    if count <= 0 {
        return (0, 0);
    }
    if columns <= 0 {
        columns = if rows > 0 {
            1 + (count - 1) / rows
        } else {
            (count as f64).sqrt().ceil() as i32
        };
    }
    rows = rows.max(1 + (count - 1) / columns);
    (rows, columns)
}

pub(crate) fn resolve_grid(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: GridRequest = parse(payload)?;
    let (rows, columns) = resolve_grid_impl(request.count, request.rows, request.columns);
    value(GridResponse { rows, columns })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ComputeRequest {
    #[serde(default)]
    photos: Vec<Option<Photo>>,
    #[serde(default)]
    options: Option<LayoutOptions>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ComputeResponse {
    tiles: Vec<Bounds>,
    canvas: Bounds,
}

fn fit_gap(gap: f64, width: f64, columns: i32) -> f64 {
    if columns <= 1 {
        gap
    } else {
        gap.min((width - columns as f64).max(0.0) / (columns as f64 - 1.0))
    }
}

pub(crate) fn compute(photos: &[Option<Photo>], options: Option<LayoutOptions>) -> (Vec<Bounds>, Bounds) {
    if photos.is_empty() {
        return (Vec::new(), Bounds::default());
    }
    let options = options.unwrap_or_default();
    let count = photos.len();
    let mut tiles = vec![Bounds::default(); count];
    let mut ratios = vec![1.0_f64; count];
    let mut min_width = f64::MAX;
    let mut min_height = f64::MAX;
    for (index, item) in photos.iter().enumerate() {
        let Some(photo) = item else { continue };
        if photo.pixel_width <= 0 || photo.pixel_height <= 0 {
            continue;
        }
        let width = photo.pixel_width as f64;
        let height = photo.pixel_height as f64;
        let crop = photo.crop_aspect_ratio;
        let ratio = if crop >= 1.0 / i32::MAX as f64 && crop <= i32::MAX as f64 {
            crop
        } else {
            width / height
        };
        ratios[index] = ratio;
        min_width = min_width.min(width.min(height * ratio));
        min_height = min_height.min(height.min(width / ratio));
    }
    if min_width == f64::MAX {
        min_width = 1.0;
        min_height = 1.0;
    }
    let mut gap = (options.gap as f64).max(0.0);
    if options.mode == 1 {
        let width = if options.output_width > 0 {
            options.output_width as f64
        } else {
            min_width
        };
        let mut y = 0.0;
        for index in 0..count {
            tiles[index] = Bounds {
                left: 0.0,
                top: y,
                width,
                height: width / ratios[index],
            };
            y = tiles[index].bottom() + gap;
        }
        let canvas = Bounds {
            left: 0.0,
            top: 0.0,
            width,
            height: tiles[count - 1].bottom(),
        };
        return (tiles, canvas);
    }
    if options.mode == 2 {
        let (rows, columns) = resolve_grid_impl(count as i32, options.rows, options.columns);
        let columns = columns as usize;
        let width = if options.output_width > 0 {
            options.output_width as f64
        } else {
            min_width.min(min_height) * columns as f64 + gap * (columns as f64 - 1.0)
        };
        gap = fit_gap(gap, width, columns as i32);
        let side = (width - gap * (columns as f64 - 1.0)) / columns as f64;
        for index in 0..count {
            tiles[index] = Bounds {
                left: (index % columns) as f64 * (side + gap),
                top: (index / columns) as f64 * (side + gap),
                width: side,
                height: side,
            };
        }
        let canvas = Bounds {
            left: 0.0,
            top: 0.0,
            width,
            height: side * rows as f64 + gap * (rows as f64 - 1.0),
        };
        return (tiles, canvas);
    }
    let mut rows_left = if options.mode == 3 {
        (count as f64).sqrt().round_ties_even() as i32
    } else {
        1
    };
    let mut ratio_left: f64 = ratios.iter().sum();
    let canvas_width = if options.output_width > 0 {
        options.output_width as f64
    } else {
        (min_height * ratio_left + gap * (count as f64 - rows_left as f64)) / rows_left as f64
    };
    let mut start = 0usize;
    let mut top = 0.0_f64;
    while rows_left > 0 {
        let target = ratio_left / rows_left as f64;
        let mut row_ratio = ratios[start];
        let mut end = start + 1;
        while end <= count - rows_left as usize {
            let next = row_ratio + ratios[end];
            if rows_left > 1 && (next - target).abs() > (row_ratio - target).abs() {
                break;
            }
            row_ratio = next;
            end += 1;
        }
        let row_gap = fit_gap(gap, canvas_width, (end - start) as i32);
        let row_height = (canvas_width - row_gap * (end - start - 1) as f64) / row_ratio;
        let mut left = 0.0_f64;
        for index in start..end {
            tiles[index] = Bounds {
                left,
                top,
                width: row_height * ratios[index],
                height: row_height,
            };
            left = tiles[index].right() + row_gap;
        }
        top += row_height + gap;
        ratio_left -= row_ratio;
        rows_left -= 1;
        start = end;
    }
    let canvas = Bounds {
        left: 0.0,
        top: 0.0,
        width: canvas_width,
        height: tiles[count - 1].bottom(),
    };
    (tiles, canvas)
}

pub(crate) fn compute_handler(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ComputeRequest = parse(payload)?;
    let (tiles, canvas) = compute(&request.photos, request.options);
    value(ComputeResponse { tiles, canvas })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PhotoOperationRequest {
    photo: Photo,
    #[serde(default, deserialize_with = "de_f64_public")]
    aspect_ratio: f64,
    #[serde(default, deserialize_with = "de_f64_public")]
    factor: f64,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PhotoResponse {
    photo: Photo,
}

pub(crate) fn crop(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PhotoOperationRequest = parse(payload)?;
    let mut photo = request.photo;
    let aspect = request.aspect_ratio;
    if !aspect.is_finite() {
        return Err(failure("aspectRatio"));
    }
    if aspect <= 0.0 {
        photo.crop_aspect_ratio = 0.0;
        return value(PhotoResponse { photo });
    }
    let mut width = photo.width.max(1.0);
    let mut height = photo.height.max(1.0);
    let center_x = photo.center_x();
    let center_y = photo.center_y();
    if width / height > aspect {
        width = height * aspect;
    } else {
        height = width / aspect;
    }
    photo.x = center_x - width / 2.0;
    photo.y = center_y - height / 2.0;
    photo.width = width;
    photo.height = height;
    photo.crop_aspect_ratio = aspect;
    value(PhotoResponse { photo })
}

pub(crate) fn scale(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PhotoOperationRequest = parse(payload)?;
    let mut photo = request.photo;
    let factor = request.factor;
    if !factor.is_finite() || factor <= 0.0 {
        return Err(failure("factor"));
    }
    let mut width = (photo.width * factor).max(1.0);
    let mut height = (photo.height * factor).max(1.0);
    if photo.crop_aspect_ratio > 0.0 {
        width = width.max(1.0);
        height = width / photo.crop_aspect_ratio;
    }
    let center_x = photo.center_x();
    let center_y = photo.center_y();
    photo.x = center_x - width / 2.0;
    photo.y = center_y - height / 2.0;
    photo.width = width;
    photo.height = height;
    value(PhotoResponse { photo })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RotationRequest {
    #[serde(default, deserialize_with = "de_f64_public")]
    degrees: f64,
}
#[derive(Serialize)]
struct NumberResponse {
    degrees: f64,
}
pub(crate) fn normalize_rotation_impl(degrees: f64) -> f64 {
    if !degrees.is_finite() {
        return 0.0;
    }
    let normalized = degrees % 360.0;
    if normalized < 0.0 {
        normalized + 360.0
    } else {
        normalized
    }
}
pub(crate) fn normalize_rotation(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: RotationRequest = parse(payload)?;
    value(NumberResponse {
        degrees: normalize_rotation_impl(request.degrees),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CopyForExportRequest {
    photo: Photo,
    mode: i32,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PhotoWireResponse {
    id: String,
    source_path: String,
    x: String,
    y: String,
    width: String,
    height: String,
    pixel_width: i32,
    pixel_height: i32,
    crop_aspect_ratio: String,
    image_scale: String,
    image_offset_x: String,
    image_offset_y: String,
    rotation_degrees: String,
}
fn wire_number(value: f64) -> String {
    if value.is_nan() {
        "NaN".to_owned()
    } else if value == f64::INFINITY {
        "Infinity".to_owned()
    } else if value == f64::NEG_INFINITY {
        "-Infinity".to_owned()
    } else {
        value.to_string()
    }
}
pub(crate) fn copy_for_export(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: CopyForExportRequest = parse(payload)?;
    let mut photo = request.photo;
    if request.mode != 2 {
        photo.image_scale = 1.0;
    }
    value(json!({
        "photo": PhotoWireResponse {
            id: photo.id,
            source_path: photo.source_path,
            x: wire_number(photo.x),
            y: wire_number(photo.y),
            width: wire_number(photo.width),
            height: wire_number(photo.height),
            pixel_width: photo.pixel_width,
            pixel_height: photo.pixel_height,
            crop_aspect_ratio: wire_number(photo.crop_aspect_ratio),
            image_scale: wire_number(photo.image_scale),
            image_offset_x: wire_number(photo.image_offset_x),
            image_offset_y: wire_number(photo.image_offset_y),
            rotation_degrees: wire_number(photo.rotation_degrees),
        }
    }))
}

fn are_touching(first: &Photo, second: &Photo) -> bool {
    let horizontal = (first.x + first.width - second.x).abs() <= CONTACT_TOLERANCE
        || (second.x + second.width - first.x).abs() <= CONTACT_TOLERANCE;
    let vertical_overlap = (first.y + first.height).min(second.y + second.height) - first.y.max(second.y);
    if horizontal && vertical_overlap > CONTACT_TOLERANCE {
        return true;
    }
    let vertical = (first.y + first.height - second.y).abs() <= CONTACT_TOLERANCE
        || (second.y + second.height - first.y).abs() <= CONTACT_TOLERANCE;
    let horizontal_overlap = (first.x + first.width).min(second.x + second.width) - first.x.max(second.x);
    vertical && horizontal_overlap > CONTACT_TOLERANCE
}

pub(crate) fn bounds_of(photos: &[Photo]) -> Result<Bounds, ProcessingError> {
    if photos.is_empty() {
        return Err(failure("至少需要一张照片。"));
    }
    let left = photos.iter().map(|p| p.x).fold(f64::INFINITY, f64::min);
    let top = photos.iter().map(|p| p.y).fold(f64::INFINITY, f64::min);
    let right = photos.iter().map(|p| p.x + p.width).fold(f64::NEG_INFINITY, f64::max);
    let bottom = photos.iter().map(|p| p.y + p.height).fold(f64::NEG_INFINITY, f64::max);
    Ok(Bounds {
        left,
        top,
        width: right - left,
        height: bottom - top,
    })
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct GroupResponse {
    key: String,
    member_indices: Vec<usize>,
    bounds: Bounds,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PhotosRequest {
    #[serde(default)]
    photos: Vec<Option<Photo>>,
}
#[derive(Serialize)]
struct GroupsResponse {
    groups: Vec<GroupResponse>,
}

fn groups_impl(source: &[Option<Photo>]) -> Result<Vec<GroupResponse>, ProcessingError> {
    let filtered: Vec<(usize, &Photo)> = source
        .iter()
        .enumerate()
        .filter_map(|(index, item)| {
            item.as_ref()
                .filter(|photo| photo.width > 0.0 && photo.height > 0.0)
                .map(|photo| (index, photo))
        })
        .collect();
    let mut groups: Vec<(String, Vec<usize>, Bounds)> = Vec::new();
    let mut visited: HashSet<String> = HashSet::new();
    for (start_index, start) in &filtered {
        if !visited.insert(start.id.clone()) {
            continue;
        }
        let mut members = vec![*start_index];
        let mut pending: VecDeque<usize> = VecDeque::new();
        pending.push_back(*start_index);
        while let Some(current_index) = pending.pop_front() {
            let current = source[current_index].as_ref().expect("filtered non-null");
            for (candidate_index, candidate) in &filtered {
                if visited.contains(&candidate.id) || !are_touching(current, candidate) {
                    continue;
                }
                visited.insert(candidate.id.clone());
                members.push(*candidate_index);
                pending.push_back(*candidate_index);
            }
        }
        let member_photos: Vec<Photo> = members
            .iter()
            .map(|index| source[*index].clone().expect("member"))
            .collect();
        let bounds = bounds_of(&member_photos)?;
        groups.push((start.id.clone(), members, bounds));
    }
    groups.sort_by(|a, b| {
        a.2.top
            .partial_cmp(&b.2.top)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.2.left.partial_cmp(&b.2.left).unwrap_or(std::cmp::Ordering::Equal))
    });
    Ok(groups
        .into_iter()
        .map(|(key, member_indices, bounds)| GroupResponse {
            key,
            member_indices,
            bounds,
        })
        .collect())
}

pub(crate) fn groups(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PhotosRequest = parse(payload)?;
    value(GroupsResponse {
        groups: groups_impl(&request.photos)?,
    })
}

pub(crate) fn bounds_of_handler(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PhotosRequest = parse(payload)?;
    let photos: Vec<Photo> = request.photos.into_iter().flatten().collect();
    value(bounds_of(&photos)?)
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct TouchResponse {
    touching: bool,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TouchRequest {
    first: Photo,
    second: Photo,
}
pub(crate) fn touching(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: TouchRequest = parse(payload)?;
    value(TouchResponse {
        touching: are_touching(&request.first, &request.second),
    })
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SnapResponse {
    found: bool,
    snap: SnapDto,
}
#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
struct SnapDto {
    neighbor_id: String,
    direction: i32,
    x: f64,
    y: f64,
    distance: f64,
}
impl Default for SnapDto {
    fn default() -> Self {
        Self {
            neighbor_id: String::new(),
            direction: 0,
            x: 0.0,
            y: 0.0,
            distance: 0.0,
        }
    }
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SnapRequest {
    moving: Photo,
    #[serde(default)]
    source: Vec<Photo>,
    #[serde(default, deserialize_with = "de_f64_public")]
    threshold: f64,
}

fn consider_snap(
    other: &Photo,
    direction: i32,
    x: f64,
    y: f64,
    edge_distance: f64,
    center_distance: f64,
    moving: &Photo,
    threshold: f64,
    best: &mut Option<SnapDto>,
) {
    let overlap = if direction == 0 || direction == 1 {
        (moving.y + moving.height).min(other.y + other.height) - moving.y.max(other.y)
    } else {
        (moving.x + moving.width).min(other.x + other.width) - moving.x.max(other.x)
    };
    let max_center_distance = (if direction == 0 || direction == 1 {
        moving.height + other.height
    } else {
        moving.width + other.width
    }) / 2.0
        + threshold;
    if edge_distance > threshold || overlap <= -threshold || center_distance > max_center_distance {
        return;
    }
    let score = edge_distance + center_distance * 0.08;
    if best.as_ref().map(|current| score < current.distance).unwrap_or(true) {
        *best = Some(SnapDto {
            neighbor_id: other.id.clone(),
            direction,
            x,
            y,
            distance: score,
        });
    }
}

fn try_find_snap_impl(moving: &Photo, source: &[Photo], threshold: f64) -> Option<SnapDto> {
    let mut best: Option<SnapDto> = None;
    for other in source {
        if other.id == moving.id {
            continue;
        }
        // Direction values: Left=0, Right=1, Up=2, Down=3.
        consider_snap(
            other,
            1,
            other.x + other.width,
            other.center_y() - moving.height / 2.0,
            (moving.x - (other.x + other.width)).abs(),
            (moving.center_y() - other.center_y()).abs(),
            moving,
            threshold,
            &mut best,
        );
        consider_snap(
            other,
            0,
            other.x - moving.width,
            other.center_y() - moving.height / 2.0,
            (moving.x + moving.width - other.x).abs(),
            (moving.center_y() - other.center_y()).abs(),
            moving,
            threshold,
            &mut best,
        );
        consider_snap(
            other,
            3,
            other.center_x() - moving.width / 2.0,
            other.y + other.height,
            (moving.y - (other.y + other.height)).abs(),
            (moving.center_x() - other.center_x()).abs(),
            moving,
            threshold,
            &mut best,
        );
        consider_snap(
            other,
            2,
            other.center_x() - moving.width / 2.0,
            other.y - moving.height,
            (moving.y + moving.height - other.y).abs(),
            (moving.center_x() - other.center_x()).abs(),
            moving,
            threshold,
            &mut best,
        );
    }
    best
}

pub(crate) fn find_snap(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: SnapRequest = parse(payload)?;
    let snap = try_find_snap_impl(&request.moving, &request.source, request.threshold);
    value(SnapResponse {
        found: snap.is_some(),
        snap: snap.unwrap_or_default(),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct GroupSnapRequest {
    #[serde(default)]
    moving_group: Vec<Photo>,
    #[serde(default)]
    source: Vec<Photo>,
    #[serde(default, deserialize_with = "de_f64_public")]
    threshold: f64,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct GroupSnapResponse {
    found: bool,
    delta_x: f64,
    delta_y: f64,
}
pub(crate) fn find_group_snap(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: GroupSnapRequest = parse(payload)?;
    let moving_ids: HashSet<&str> = request.moving_group.iter().map(|p| p.id.as_str()).collect();
    let mut best: Option<SnapDto> = None;
    let mut best_photo: Option<&Photo> = None;
    for member in &request.moving_group {
        let filtered: Vec<Photo> = request
            .source
            .iter()
            .filter(|photo| !moving_ids.contains(photo.id.as_str()))
            .cloned()
            .collect();
        if let Some(candidate) = try_find_snap_impl(member, &filtered, request.threshold) {
            if best.as_ref().map(|current| candidate.distance < current.distance).unwrap_or(true) {
                best = Some(candidate);
                best_photo = Some(member);
            }
        }
    }
    match (best, best_photo) {
        (Some(snap), Some(photo)) => value(GroupSnapResponse {
            found: true,
            delta_x: snap.x - photo.x,
            delta_y: snap.y - photo.y,
        }),
        _ => value(GroupSnapResponse {
            found: false,
            delta_x: 0.0,
            delta_y: 0.0,
        }),
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct InsertionResponse {
    found: bool,
    insertion: InsertionDto,
}
#[derive(Serialize, Default)]
#[serde(rename_all = "camelCase")]
struct InsertionDto {
    direction: i32,
    seam: f64,
    x: f64,
    y: f64,
    shifted_photo_ids: Vec<String>,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct InsertionRequest {
    #[serde(default)]
    source: Vec<Option<Photo>>,
    #[serde(default, deserialize_with = "de_f64_public")]
    drop_x: f64,
    #[serde(default, deserialize_with = "de_f64_public")]
    drop_y: f64,
    #[serde(default, deserialize_with = "de_f64_public")]
    threshold: f64,
    #[serde(default, deserialize_with = "de_f64_public")]
    target_width: f64,
    #[serde(default, deserialize_with = "de_f64_public")]
    target_height: f64,
}
pub(crate) fn find_insertion(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: InsertionRequest = parse(payload)?;
    let groups = groups_impl(&request.source)?;
    let mut best: Option<InsertionDto> = None;
    let mut best_distance = f64::MAX;
    for group in groups {
        let members: Vec<Photo> = group
            .member_indices
            .iter()
            .map(|index| request.source[*index].clone().expect("group member"))
            .collect();
        for first in &members {
            for second in &members {
                if (first.x + first.width - second.x).abs() <= CONTACT_TOLERANCE {
                    let low = first.y.max(second.y);
                    let high = (first.y + first.height).min(second.y + second.height);
                    let distance = (request.drop_x - (first.x + first.width)).abs();
                    if high > low
                        && distance <= request.threshold
                        && request.drop_y >= low - request.threshold
                        && request.drop_y <= high + request.threshold
                        && distance < best_distance
                    {
                        let seam = (first.x + first.width + second.x) / 2.0;
                        let center_y = (first.center_y() + second.center_y()) / 2.0;
                        let shifted = members
                            .iter()
                            .filter(|p| p.x >= seam - CONTACT_TOLERANCE)
                            .map(|p| p.id.clone())
                            .collect();
                        best = Some(InsertionDto {
                            direction: 1,
                            seam,
                            x: seam,
                            y: center_y - request.target_height / 2.0,
                            shifted_photo_ids: shifted,
                        });
                        best_distance = distance;
                    }
                }
                if (second.x + second.width - first.x).abs() <= CONTACT_TOLERANCE {
                    let low = first.y.max(second.y);
                    let high = (first.y + first.height).min(second.y + second.height);
                    let distance = (request.drop_x - (second.x + second.width)).abs();
                    if high > low
                        && distance <= request.threshold
                        && request.drop_y >= low - request.threshold
                        && request.drop_y <= high + request.threshold
                        && distance < best_distance
                    {
                        let seam = (second.x + second.width + first.x) / 2.0;
                        let center_y = (first.center_y() + second.center_y()) / 2.0;
                        let shifted = members
                            .iter()
                            .filter(|p| p.x >= seam - CONTACT_TOLERANCE)
                            .map(|p| p.id.clone())
                            .collect();
                        best = Some(InsertionDto {
                            direction: 0,
                            seam,
                            x: seam,
                            y: center_y - request.target_height / 2.0,
                            shifted_photo_ids: shifted,
                        });
                        best_distance = distance;
                    }
                }
                if (first.y + first.height - second.y).abs() <= CONTACT_TOLERANCE {
                    let low = first.x.max(second.x);
                    let high = (first.x + first.width).min(second.x + second.width);
                    let distance = (request.drop_y - (first.y + first.height)).abs();
                    if high > low
                        && distance <= request.threshold
                        && request.drop_x >= low - request.threshold
                        && request.drop_x <= high + request.threshold
                        && distance < best_distance
                    {
                        let seam = (first.y + first.height + second.y) / 2.0;
                        let center_x = (first.center_x() + second.center_x()) / 2.0;
                        let shifted = members
                            .iter()
                            .filter(|p| p.y >= seam - CONTACT_TOLERANCE)
                            .map(|p| p.id.clone())
                            .collect();
                        best = Some(InsertionDto {
                            direction: 3,
                            seam,
                            x: center_x - request.target_width / 2.0,
                            y: seam,
                            shifted_photo_ids: shifted,
                        });
                        best_distance = distance;
                    }
                }
                if (second.y + second.height - first.y).abs() <= CONTACT_TOLERANCE {
                    let low = first.x.max(second.x);
                    let high = (first.x + first.width).min(second.x + second.width);
                    let distance = (request.drop_y - (second.y + second.height)).abs();
                    if high > low
                        && distance <= request.threshold
                        && request.drop_x >= low - request.threshold
                        && request.drop_x <= high + request.threshold
                        && distance < best_distance
                    {
                        let seam = (second.y + second.height + first.y) / 2.0;
                        let center_x = (first.center_x() + second.center_x()) / 2.0;
                        let shifted = members
                            .iter()
                            .filter(|p| p.y >= seam - CONTACT_TOLERANCE)
                            .map(|p| p.id.clone())
                            .collect();
                        best = Some(InsertionDto {
                            direction: 2,
                            seam,
                            x: center_x - request.target_width / 2.0,
                            y: seam,
                            shifted_photo_ids: shifted,
                        });
                        best_distance = distance;
                    }
                }
            }
        }
    }
    value(InsertionResponse {
        found: best.is_some(),
        insertion: best.unwrap_or_default(),
    })
}

// ---------- export settings ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MaxBytesRequest {
    #[serde(default, deserialize_with = "de_f64_public")]
    megabytes: f64,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct MaxBytesResponse {
    bytes: i64,
}
pub(crate) fn max_bytes(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: MaxBytesRequest = parse(payload)?;
    let bytes = (request.megabytes * 1024.0 * 1024.0).round_ties_even() as i64;
    value(MaxBytesResponse { bytes })
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SettingsResponse {
    #[serde(flatten)]
    settings: ExportSettingsState,
    max_bytes: i64,
    background_b: u8,
    background_g: u8,
    background_r: u8,
}
fn parse_hex_byte(hex: &str, start: usize) -> Result<u8, ProcessingError> {
    u8::from_str_radix(&hex[start..start + 2], 16).map_err(|error| failure(error.to_string()))
}
pub(crate) fn normalize_settings(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        #[serde(flatten)]
        settings: ExportSettingsState,
    }
    let mut request: Request = parse(payload)?;
    request.settings.normalize();
    let bytes = (request.settings.maximum_file_size_megabytes * 1024.0 * 1024.0).round_ties_even() as i64;
    let hex = &request.settings.background_color_hex;
    value(SettingsResponse {
        max_bytes: bytes,
        background_b: parse_hex_byte(hex, 5)?,
        background_g: parse_hex_byte(hex, 3)?,
        background_r: parse_hex_byte(hex, 1)?,
        settings: request.settings,
    })
}

// ---------- workspace helpers ----------

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SourcesRequest {
    #[serde(default)]
    sources: Vec<String>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SummaryResponse {
    summary: Option<String>,
    full_tooltip: String,
}
pub(crate) fn import_summary(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: SourcesRequest = parse(payload)?;
    let mut dirs: Vec<String> = Vec::new();
    for source in request.sources {
        let dir = parent_path(&source);
        if dir.trim().is_empty() {
            continue;
        }
        if !dirs.iter().any(|existing| existing.eq_ignore_ascii_case(&dir)) {
            dirs.push(dir);
        }
    }
    let tooltip = dirs.join("\r\n");
    let summary = match dirs.len() {
        0 => None,
        1 => Some(dirs[0].clone()),
        count => Some(format!("{} 等 {} 个目录", dirs[0], count)),
    };
    value(SummaryResponse {
        summary,
        full_tooltip: tooltip,
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OutputDirectoryRequest {
    #[serde(default)]
    output_directory: String,
    #[serde(default)]
    sources: Vec<String>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct OutputDirectoryResponse {
    directory: Option<String>,
}
pub(crate) fn output_directory(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: OutputDirectoryRequest = parse(payload)?;
    let directory = if !request.output_directory.trim().is_empty() {
        Some(request.output_directory)
    } else {
        request
            .sources
            .iter()
            .find(|source| !source.trim().is_empty())
            .map(|source| combine(&parent_path(source), "拼版输出"))
    };
    value(OutputDirectoryResponse { directory })
}

fn format_two(value: f64) -> String {
    let text = format!("{value:.2}");
    if text.contains('.') {
        let trimmed = text.trim_end_matches('0').trim_end_matches('.');
        trimmed.to_owned()
    } else {
        text
    }
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PrintHintRequest {
    active_count: i32,
    bounds: Bounds,
    ppi: i32,
}
#[derive(Serialize)]
struct TextResponse {
    text: String,
}
pub(crate) fn print_hint(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PrintHintRequest = parse(payload)?;
    if request.active_count == 0 {
        return value(TextResponse { text: String::new() });
    }
    let bounds = request.bounds;
    let mut max_scale = (16000.0 / bounds.width).min(16000.0 / bounds.height);
    max_scale = max_scale.min((40_000_000.0 / (bounds.width * bounds.height)).sqrt());
    let scale = max_scale.min(1.0);
    let width = ((bounds.width * scale).round_ties_even() as i32).max(1);
    let height = ((bounds.height * scale).round_ties_even() as i32).max(1);
    let width_in = format_two(width as f64 / request.ppi as f64);
    let height_in = format_two(height as f64 / request.ppi as f64);
    value(TextResponse {
        text: format!("预计 {width} × {height} px · {width_in} × {height_in} 英寸"),
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct GridDimensionRequest {
    rows: i32,
    columns: i32,
    change_rows: bool,
    value: i32,
    active_count: i32,
}
pub(crate) fn grid_dimension(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: GridDimensionRequest = parse(payload)?;
    let mut rows = if request.change_rows { request.value } else { request.rows };
    let mut columns = if request.change_rows { request.columns } else { request.value };
    if rows.wrapping_mul(columns) < request.active_count {
        if request.change_rows {
            columns = 0;
        } else {
            rows = 0;
        }
    }
    value(GridResponse { rows, columns })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MoveIndexRequest {
    from: i32,
    slot: i32,
    count: i32,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct MoveIndexResponse {
    valid: bool,
    to: i32,
}
pub(crate) fn move_index(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: MoveIndexRequest = parse(payload)?;
    let to = if request.slot > request.from { request.slot - 1 } else { request.slot };
    let valid = request.from >= 0
        && to != request.from
        && to >= 0
        && to < request.count
        && request.from < request.count;
    value(MoveIndexResponse { valid, to })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ImportPlanRequest {
    #[serde(default)]
    inputs: Vec<String>,
    #[serde(default)]
    known_sources: Vec<String>,
    #[serde(default)]
    extensions: Vec<String>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ImportPlanResponse {
    files: Vec<String>,
    candidates: Vec<String>,
}
fn natural_segments(name: &str) -> Vec<&str> {
    let mut parts = Vec::new();
    let mut start = 0usize;
    let mut digits = false;
    for (index, ch) in name.char_indices() {
        let is_digit = ch.is_ascii_digit();
        if index > start && is_digit != digits {
            parts.push(&name[start..index]);
            start = index;
        }
        digits = is_digit;
    }
    if start < name.len() {
        parts.push(&name[start..]);
    }
    parts
}
fn numeric_cmp(left: &str, right: &str) -> std::cmp::Ordering {
    let left = left.trim_start_matches('0');
    let right = right.trim_start_matches('0');
    left.len().cmp(&right.len()).then_with(|| left.cmp(right))
}
fn natural_cmp(left: &str, right: &str) -> std::cmp::Ordering {
    let a = natural_segments(left);
    let b = natural_segments(right);
    for (x, y) in a.iter().zip(b.iter()) {
        let x_num = !x.is_empty() && x.bytes().all(|b| b.is_ascii_digit());
        let y_num = !y.is_empty() && y.bytes().all(|b| b.is_ascii_digit());
        let comparison = if x_num && y_num {
            numeric_cmp(x, y)
        } else {
            x.to_ascii_lowercase().cmp(&y.to_ascii_lowercase())
        };
        if comparison != std::cmp::Ordering::Equal {
            return comparison;
        }
    }
    a.len().cmp(&b.len())
}
fn is_photo_extension(path: &str, extensions: &[String]) -> bool {
    let ext = extension(path);
    extensions.iter().any(|candidate| candidate.eq_ignore_ascii_case(&ext))
}
pub(crate) fn import_plan(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ImportPlanRequest = parse(payload)?;
    let extensions: Vec<String> = if request.extensions.is_empty() {
        [".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif"]
            .iter()
            .map(|s| (*s).to_owned())
            .collect()
    } else {
        request.extensions
    };
    let mut files: Vec<String> = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();
    for input in request.inputs {
        if input.trim().is_empty() {
            continue;
        }
        let path = std::path::Path::new(&input);
        if path.is_dir() {
            if let Ok(entries) = std::fs::read_dir(path) {
                for entry in entries.flatten() {
                    if entry.file_type().map(|ft| ft.is_file()).unwrap_or(false) {
                        let full = normalize_full(&entry.path().to_string_lossy()).unwrap_or_else(|_| path_text(&entry.path()));
                        if is_photo_extension(&full, &extensions) && seen.insert(full.to_lowercase()) {
                            files.push(full);
                        }
                    }
                }
            }
        } else if path.is_file() && is_photo_extension(&input, &extensions) {
            let full = normalize_full(&input)?;
            if seen.insert(full.to_lowercase()) {
                files.push(full);
            }
        }
    }
    let known: HashSet<String> = request.known_sources.iter().map(|p| p.to_lowercase()).collect();
    let mut candidates: Vec<String> = files
        .iter()
        .filter(|path| !known.contains(&path.to_lowercase()))
        .cloned()
        .collect();
    candidates.sort_by(|a, b| natural_cmp(&file_name(a), &file_name(b)));
    value(ImportPlanResponse { files, candidates })
}

// ---------- workspace snapshots / history / prepare ----------

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Snapshot {
    layout: ModeState,
    photos: Vec<Photo>,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CaptureRequest {
    layout: ModeState,
    #[serde(default)]
    photos: Vec<Photo>,
}
#[derive(Serialize)]
struct SnapshotResponse {
    snapshot: String,
}
pub(crate) fn capture_undo(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: CaptureRequest = parse(payload)?;
    let snapshot = serde_json::to_string(&Snapshot {
        layout: request.layout,
        photos: request.photos,
    })
    .map_err(|error| failure(error.to_string()))?;
    value(SnapshotResponse { snapshot })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RecordUndoRequest {
    #[serde(default)]
    undo: Vec<String>,
    #[serde(default)]
    redo: Vec<String>,
    #[serde(default)]
    snapshot: String,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct HistoryResponse {
    applied: bool,
    restored_layout: Option<ModeState>,
    restored_photos: Option<Vec<Photo>>,
    undo: Vec<String>,
    redo: Vec<String>,
}
pub(crate) fn record_undo(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: RecordUndoRequest = parse(payload)?;
    let mut undo = request.undo;
    let mut redo = request.redo;
    if !request.snapshot.trim().is_empty() {
        undo.push(request.snapshot);
        if undo.len() > 80 {
            undo.remove(0);
        }
        redo.clear();
    }
    value(HistoryResponse {
        applied: false,
        restored_layout: None,
        restored_photos: None,
        undo,
        redo,
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ApplyHistoryRequest {
    #[serde(default)]
    undo: Vec<String>,
    #[serde(default)]
    redo: Vec<String>,
    is_undo: bool,
    #[serde(default)]
    current_snapshot: String,
}
pub(crate) fn apply_history(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: ApplyHistoryRequest = parse(payload)?;
    let is_undo = request.is_undo;
    let (mut from, mut to) = if is_undo {
        (request.undo, request.redo)
    } else {
        (request.redo, request.undo)
    };
    let unchanged = |from: Vec<String>, to: Vec<String>| -> Result<Value, ProcessingError> {
        let response = if is_undo {
            HistoryResponse {
                applied: false,
                restored_layout: None,
                restored_photos: None,
                undo: from,
                redo: to,
            }
        } else {
            HistoryResponse {
                applied: false,
                restored_layout: None,
                restored_photos: None,
                undo: to,
                redo: from,
            }
        };
        value(response)
    };
    if from.is_empty() {
        return unchanged(from, to);
    }
    let last = from.last().cloned().unwrap_or_default();
    let parsed: Value = serde_json::from_str(&last).map_err(|error| failure(error.to_string()))?;
    if parsed.is_null() {
        return unchanged(from, to);
    }
    let restored: Snapshot = serde_json::from_value(parsed).map_err(|error| failure(error.to_string()))?;
    to.push(request.current_snapshot);
    from.pop();
    let response = if is_undo {
        HistoryResponse {
            applied: true,
            restored_layout: Some(restored.layout),
            restored_photos: Some(restored.photos),
            undo: from,
            redo: to,
        }
    } else {
        HistoryResponse {
            applied: true,
            restored_layout: Some(restored.layout),
            restored_photos: Some(restored.photos),
            undo: to,
            redo: from,
        }
    };
    value(response)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PrepareRequest {
    #[serde(default)]
    landscape: Vec<Photo>,
    #[serde(default)]
    portrait: Vec<Photo>,
    layout: ModeState,
    output_width: i32,
    #[serde(default)]
    watermark: Option<PhotoWatermarkState>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PreparedJob {
    key: String,
    photos: Vec<Photo>,
    bounds: Bounds,
    pixels_per_unit: f64,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PrepareResponse {
    jobs: Vec<PreparedJob>,
    watermark: Option<PhotoWatermarkState>,
}
pub(crate) fn prepare_export(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let request: PrepareRequest = parse(payload)?;
    let options = LayoutOptions {
        mode: request.layout.mode,
        output_width: request.output_width,
        gap: request.layout.gap,
        rows: request.layout.rows,
        columns: request.layout.columns,
    };
    let mut jobs = Vec::new();
    for group in [request.landscape, request.portrait] {
        if group.is_empty() {
            continue;
        }
        let mut copies = group;
        for photo in &mut copies {
            if options.mode != 2 {
                photo.image_scale = 1.0;
            }
        }
        let source: Vec<Option<Photo>> = copies.iter().cloned().map(Some).collect();
        let (tiles, bounds) = compute(&source, Some(options));
        for (index, photo) in copies.iter_mut().enumerate() {
            photo.x = tiles[index].left;
            photo.y = tiles[index].top;
            photo.width = tiles[index].width;
            photo.height = tiles[index].height;
        }
        let key = copies.first().map(|photo| photo.id.clone()).unwrap_or_default();
        jobs.push(PreparedJob {
            key,
            photos: copies,
            bounds,
            pixels_per_unit: 1.0,
        });
    }
    let watermark = request.watermark.and_then(|mut mark| {
        if mark.top_enabled || mark.bottom_enabled {
            mark.normalize();
            Some(mark)
        } else {
            None
        }
    });
    value(PrepareResponse { jobs, watermark })
}

pub(crate) fn watermark_normalize(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    let mut state: PhotoWatermarkState = parse(payload)?;
    state.normalize();
    value(state)
}

pub(crate) fn watermark_sources(payload: Value, _binary: &[u8], _cancel: &crate::Cancellation) -> Result<Value, ProcessingError> {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        #[serde(default)]
        preset_options: WatermarkOptionsState,
        watermark: PhotoWatermarkState,
        #[serde(default)]
        watermarks_root: String,
    }
    #[derive(Serialize)]
    struct Source {
        label: String,
        path: String,
        opacity: f64,
    }
    let request: Request = parse(payload)?;
    let mut sources: Vec<Source> = Vec::new();
    for preset in request.preset_options.presets.iter().flatten() {
        for portrait in [false, true] {
            let path = preset_file_path(preset, portrait, &request.watermarks_root);
            if path.is_empty() || !std::path::Path::new(&path).exists() {
                continue;
            }
            let orientation = if portrait { "竖版" } else { "横版" };
            sources.push(Source {
                label: format!("{} · {}", preset.name, orientation),
                path,
                opacity: preset.opacity,
            });
        }
    }
    let mark = &request.watermark;
    if !mark.source_path.trim().is_empty() && std::path::Path::new(&mark.source_path).exists() {
        let duplicate = sources.iter().any(|source| source.path.eq_ignore_ascii_case(&mark.source_path));
        if !duplicate {
            sources.push(Source {
                label: format!("导入水印 · {}", file_name(&mark.source_path)),
                path: mark.source_path.clone(),
                opacity: mark.opacity,
            });
        }
    }
    value(json!({ "sources": sources }))
}

pub(crate) fn preset_file_path(preset: &WatermarkPresetState, portrait: bool, root: &str) -> String {
    let Some(slot) = preset.slot_opt(portrait) else {
        return String::new();
    };
    if let Some(pending) = &slot.pending_path {
        return pending.clone();
    }
    if !valid_name(&slot.cached_file_name) {
        return String::new();
    }
    let folder = combine(root, &normalize_guid(&preset.id));
    combine(&folder, &slot.cached_file_name)
}
