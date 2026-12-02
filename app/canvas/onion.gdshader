// Onion-skin drawing: a cel's premultiplied tile, tinted toward `tint` and faded by `opacity`.
// Keeps the drawing's alpha (line shapes, soft edges) and most of its darkness.
// The normal channel of the CanvasTexture carries the current drawing's tile at the same spot (or a transparent
// pixel): the onion shows only where that drawing is transparent, as if drawn under it, so pixels the current
// drawing shares with a neighbour (a duplicate) keep their own colour.
shader_type canvas_item;
render_mode blend_premul_alpha, unshaded;

uniform vec3 tint = vec3(1.0, 0.2, 0.2);
uniform float tint_amount = 0.75;
uniform float opacity = 0.5;

void fragment() {
	vec4 c = texture(TEXTURE, UV);
	float cover = texture(NORMAL_TEXTURE, UV).a;
	vec3 straight = c.a > 0.0 ? c.rgb / c.a : vec3(0.0);
	float a = c.a * opacity * (1.0 - cover);
	COLOR = vec4(mix(straight, tint, tint_amount) * a, a);
}
