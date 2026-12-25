<?php
/**
 * Plugin Name: RBR Export to Ghost
 * Plugin URI: 
 * Description: Exportiert WordPress-Beiträge und Medien über eine REST-API für den Import in Ghost CMS.
 * Version: 1.3.0
 * Author: Roland Brunner 
 * Author URI: 
 * License: AGPL-3.0-only
 * License URI: https://www.gnu.org/licenses/agpl-3.0.txt
 * Text Domain: rbr-export-ghost
 * Domain Path: /languages
 *
 * Copyright (c) 2026 Roland Brunner
 * SPDX-License-Identifier: AGPL-3.0-only
 */

if (!defined('ABSPATH')) {
    exit;
}

define('RBR_EXPORT_VERSION', '1.3.0');
define('RBR_EXPORT_PATH', plugin_dir_path(__FILE__));
define('RBR_EXPORT_URL', plugin_dir_url(__FILE__));

register_activation_hook(__FILE__, 'rbr_export_activate');
register_deactivation_hook(__FILE__, 'rbr_export_deactivate');

function rbr_export_activate() {
    flush_rewrite_rules();
}

function rbr_export_deactivate() {
    flush_rewrite_rules();
}

/**
 * Sanitisiert den per_page-Wert und bewahrt -1 für "alle".
 */
function rbr_sanitize_per_page($value) {
    return (int) $value;
}

add_action('rest_api_init', function () {
    // 1. Endpunkt: Alle Post-IDs abrufen
    register_rest_route('custom/v1', '/posts-ids', array(
        'methods'  => 'GET',
        'callback' => 'rbr_get_all_post_ids',
        'permission_callback' => '__return_true',
        'args' => array(
            'post_type' => array(
                'default' => 'post',
                'sanitize_callback' => 'sanitize_text_field',
            ),
            'per_page' => array(
                'default' => -1,
                'sanitize_callback' => 'rbr_sanitize_per_page',
            ),
            // Seit 1.1.0: nur Beiträge dieser Kategorien (IDs mit Komma getrennt, Unterkategorien eingeschlossen)
            'categories' => array(
                'default' => '',
                'sanitize_callback' => 'rbr_sanitize_id_list',
            ),
        ),
    ));

    // Seit 1.1.0: Alle Kategorien (für die Auswahl beim Abruf)
    register_rest_route('custom/v1', '/categories', array(
        'methods'  => 'GET',
        'callback' => 'rbr_get_categories',
        'permission_callback' => '__return_true',
    ));

    // 2. Endpunkt: Content & Medien für eine bestimmte Post-ID
    register_rest_route('custom/v1', '/post-details/(?P<id>\d+)', array(
        'methods'  => 'GET',
        'callback' => 'rbr_get_post_details_with_media',
        'permission_callback' => '__return_true',
    ));

    // 3. Endpunkt: Kategorien/Tags für alle Beiträge
    register_rest_route('custom/v1', '/post-taxonomies/(?P<id>\d+)', array(
        'methods'  => 'GET',
        'callback' => 'rbr_get_post_taxonomies',
        'permission_callback' => '__return_true',
    ));

    // 4. Endpunkt: Alle Medien-Dateien (Attachments) abrufen
    register_rest_route('custom/v1', '/media', array(
        'methods'  => 'GET',
        'callback' => 'rbr_get_all_media',
        'permission_callback' => '__return_true',
        'args' => array(
            'per_page' => array(
                'default' => -1,
                'sanitize_callback' => 'rbr_sanitize_per_page',
            ),
        ),
    ));

    // 5. Endpunkt: Medien-Datei direkt über ID abrufen
    register_rest_route('custom/v1', '/media/(?P<id>\d+)', array(
        'methods'  => 'GET',
        'callback' => 'rbr_get_media_by_id',
        'permission_callback' => '__return_true',
    ));
});

/**
 * Liefert ein Array mit allen veröffentlichten Post-IDs (Beiträge oder Seiten).
 */
function rbr_get_all_post_ids($request) {
    $post_type  = sanitize_text_field($request['post_type']);
    // Seit 1.2.0 nur noch Beiträge und Seiten – andere Typen (z. B. geschützte Passster-Bereiche) sind nicht öffentlich
    if (!rbr_is_exported_type($post_type)) {
        return new WP_Error('invalid_post_type', 'Nur Beiträge (post) und Seiten (page) werden exportiert.', array('status' => 400));
    }
    $per_page   = rbr_sanitize_per_page($request['per_page']);
    $categories = rbr_sanitize_id_list($request['categories']);

    $args = array(
        'post_type'      => $post_type,
        'post_status'    => 'publish',
        'numberposts'    => $per_page,
        'fields'         => 'ids',
        'orderby'        => 'date',
        'order'          => 'ASC',
    );

    // Kategorie-Filter (inkl. Unterkategorien) – nur Beiträge haben Kategorien
    $category_ids = $categories === '' ? array() : array_map('intval', explode(',', $categories));
    if (!empty($category_ids)) {
        $args['tax_query'] = array(array(
            'taxonomy'         => 'category',
            'field'            => 'term_id',
            'terms'            => $category_ids,
            'include_children' => true,
        ));
    }

    $post_ids = get_posts($args);

    // Mit Filter ist "nichts gefunden" ein gültiges Ergebnis; ohne Filter bleibt es beim bisherigen 404
    if (empty($post_ids) && empty($category_ids)) {
        return new WP_Error('no_posts', 'Keine Beiträge gefunden.', array('status' => 404));
    }

    return rest_ensure_response(array(
        'count' => count($post_ids),
        'post_type' => $post_type,
        // Zeigt dem Importer, dass der Filter angewendet wurde (ältere Versionen ignorieren ihn)
        'categories' => $category_ids,
        'ids' => $post_ids,
    ));
}

/**
 * Seit 1.1.0: Liste der Kategorien mit Anzahl veröffentlichter Beiträge.
 */
function rbr_get_categories($request) {
    $terms = get_categories(array('hide_empty' => false, 'orderby' => 'name', 'order' => 'ASC'));
    $result = array();
    foreach ($terms as $term) {
        $result[] = array(
            'id'     => (int) $term->term_id,
            'name'   => html_entity_decode($term->name, ENT_QUOTES, 'UTF-8'),
            'slug'   => $term->slug,
            'parent' => (int) $term->parent,
            'count'  => (int) $term->count,
        );
    }
    return rest_ensure_response(array(
        'version'    => RBR_EXPORT_VERSION,
        'categories' => $result,
    ));
}

/**
 * Kommagetrennte Liste von IDs bereinigen ("12, 7,x" -> "12,7").
 */
function rbr_sanitize_id_list($value) {
    $ids = array_filter(array_map('intval', explode(',', (string) $value)), function ($id) { return $id > 0; });
    return implode(',', array_unique($ids));
}

/**
 * Liefert Content, Featured Image, Kategorien, Keywords, Comments und alle im HTML/Post genutzten Medien-URLs.
 */
function rbr_get_post_details_with_media($data) {
    $post_id = intval($data['id']);
    $post = get_post($post_id);

    if (!$post || $post->post_status !== 'publish' || !rbr_is_exported_type($post->post_type)) {
        return new WP_Error('no_post', 'Beitrag nicht gefunden.', array('status' => 404));
    }

    $content = apply_filters('the_content', $post->post_content);
    $media_urls = array();

    // Seit 1.2.0: geschützte Inhalte (Passster-Bereiche, WordPress-Kennwort) nur mit Export-Schlüssel
    $authorized = rbr_has_export_key();
    $protected = rbr_collect_protected_areas($post, $content, $authorized);
    $password_protected = $post->post_password !== '';
    if ($password_protected) {
        // Bisher wurde der Inhalt trotz Kennwort öffentlich ausgeliefert
        $content = $authorized ? rbr_render_content($post->post_content) : '';
    }
    foreach ($protected as $area) {
        if (!empty($area['content'])) {
            $media_urls = array_merge($media_urls, rbr_extract_image_urls($area['content']));
        }
    }

    // 1. Featured Image (Titelbild) auslesen
    $featured_image_url = '';
    $featured_image_id = get_post_thumbnail_id($post_id);
    if ($featured_image_id) {
        $featured_image_url = wp_get_attachment_url($featured_image_id);
        if ($featured_image_url) {
            $media_urls[] = $featured_image_url;
        }
    }

    // 2. Inhaltsbilder aus dem HTML extrahieren (via Regex für <img> Tags) – bei Kennwortschutz nur mit Schlüssel
    $hidden = $password_protected && !$authorized;
    if (!$hidden) {
        $media_urls = array_merge($media_urls, rbr_extract_image_urls($post->post_content));
    }

    // 3. Attachments die mit dem Post verknüpft sind
    $attachments = $hidden ? array() : get_posts(array(
        'post_type'      => 'attachment',
        'numberposts'    => -1,
        'post_status'    => null,
        'post_parent'    => $post_id,
        'fields'         => 'ids',
        'post_mime_type' => 'image',
    ));

    foreach ($attachments as $att_id) {
        $att_url = wp_get_attachment_url($att_id);
        if ($att_url) {
            $media_urls[] = $att_url;
        }
    }

    // Duplikate entfernen
    $unique_media = array_values(array_unique($media_urls));

    // 4. Kategorien - bestimme das Primäre (erste Kategorie oder nach slug sortiert)
    $categories = array();
    $primary_category = null;
    $cats = get_the_category($post_id);
    if (!empty($cats) && !is_wp_error($cats)) {
        // Sortiere nach term_id (älteste/erste Kategorie wird primär)
        usort($cats, function($a, $b) {
            return $a->term_id <=> $b->term_id;
        });
        foreach ($cats as $cat) {
            $is_primary = ($cat->term_id === $cats[0]->term_id);
            $categories[] = array(
                'id'      => intval($cat->term_id),
                'name'    => $cat->name,
                'slug'    => $cat->slug,
                'primary' => $is_primary,
            );
            if ($is_primary) {
                $primary_category = $cat->name;
            }
        }
    }

    // 5. Tags (post_tag Taxonomy)
    $tags = array();
    $post_tags = get_the_tags($post_id);
    if (!empty($post_tags) && !is_wp_error($post_tags)) {
        foreach ($post_tags as $tag) {
            $tags[] = array(
                'id'    => intval($tag->term_id),
                'name'  => $tag->name,
                'slug'  => $tag->slug,
            );
        }
    }

    // 6. Keywords (aus Yoast SEO oder Rank Math oder Custom Field)
    $keywords = '';
    // Yoast SEO: Prüfe auf Meta-Key direkt (funktioniert in allen Versionen)
    $yoast_kw = get_post_meta($post_id, '_yoast_wpseo_focuskw', true);
    if (!empty($yoast_kw)) {
        $keywords = $yoast_kw;
    }
    // Rank Math
    if (empty($keywords) && function_exists('rank_math_get_single_post_data')) {
        $rank_data = rank_math_get_single_post_data($post_id);
        if (method_exists($rank_data, 'get_keywords')) {
            $kw = $rank_data->get_keywords();
            if (!empty($kw)) {
                $keywords = $kw;
            }
        }
    }
    // Fallback: Custom Field 'post_keywords'
    if (empty($keywords)) {
        $keywords = get_post_meta($post_id, 'post_keywords', true);
    }
    // Fallback: Tags als Keywords
    if (empty($keywords) && !empty($tags)) {
        $keywords = implode(', ', array_column($tags, 'name'));
    }
    // Fallback: Kategorien als Keywords
    if (empty($keywords) && !empty($categories)) {
        $keywords = implode(', ', array_column($categories, 'name'));
    }

    // 6. Kommentare
    $comments = array();
    $wp_comments = get_comments(array(
        'post_id' => $post_id,
        'status'  => 'approve',
        'number'  => 500,
        'orderby' => 'comment_date_gmt',
        'order'   => 'ASC',
    ));
    foreach ($wp_comments as $comment) {
        $comments[] = array(
            'id'          => intval($comment->comment_ID),
            'author_name'  => $comment->comment_author,
            // Seit 1.3.0: E-Mail-Adressen nur mit Export-Schlüssel, sonst leer
            'author_email' => $authorized ? $comment->comment_author_email : '',
            'author_url'   => $comment->comment_author_url,
            'content'      => $comment->comment_content,
            'date'         => mysql_to_rfc3339($comment->comment_date),
            // Typ: 'comment', 'pingback', 'trackback' oder Reaktionen anderer Plugins ('like', 'repost')
            'type'         => get_comment_type($comment),
            // Antwort auf diesen Kommentar (0 = keine Antwort)
            'parent'       => intval($comment->comment_parent),
        );
    }

    $response = array(
        'id'             => intval($post->ID),
        'title'          => $post->post_title,
        'slug'           => $post->post_name,
        'date'           => mysql_to_rfc3339($post->post_date),
        // Dasselbe Datum in UTC, damit die Zeitzone beim Import eindeutig ist
        'date_gmt'       => mysql_to_rfc3339($post->post_date_gmt),
        'content'        => $content,
        'excerpt'        => wp_trim_words(strip_tags($post->post_excerpt), 55),
        'author'         => array(
            'id'   => intval($post->post_author),
            'name' => get_the_author_meta('display_name', $post->post_author),
        ),
        'featured_image' => $featured_image_url,
        'categories'     => $categories,
        'primary_category' => $primary_category,
        'tags'           => $tags,
        'keywords'       => $keywords,
        'comments'       => $comments,
        'media_files'    => $unique_media,
        // Seit 1.2.0: ganzer Beitrag mit WordPress-Kennwort geschützt (Inhalt nur mit Export-Schlüssel)
        'password_protected' => $password_protected,
        // Seit 1.2.0: geschützte Bereiche in Reihenfolge der Formulare; content = null ohne Export-Schlüssel
        'protected_areas' => $protected,
        'protected_authorized' => $authorized,
    );

    $result = rest_ensure_response($response);
    if ($authorized) {
        // Ein Seiten-Cache darf die Antwort mit Schlüssel nicht an andere ausliefern
        $result->header('Cache-Control', 'no-store, private');
    }
    return $result;
}

/**
 * Nur Beiträge und Seiten werden exportiert.
 */
function rbr_is_exported_type($post_type) {
    return in_array($post_type, array('post', 'page'), true);
}

/**
 * Export-Schlüssel: Konstante RBR_EXPORT_KEY in wp-config.php oder der unter Werkzeuge → RBR Export angezeigte Schlüssel.
 */
function rbr_get_export_key() {
    if (defined('RBR_EXPORT_KEY') && RBR_EXPORT_KEY !== '') {
        return (string) RBR_EXPORT_KEY;
    }
    $key = get_option('rbr_export_key', '');
    if ($key === '') {
        $key = wp_generate_password(40, false, false);
        update_option('rbr_export_key', $key, false);
    }
    return $key;
}

/**
 * Hat die Anfrage den richtigen Export-Schlüssel (Header X-RBR-Export-Key)?
 */
function rbr_has_export_key() {
    $sent = isset($_SERVER['HTTP_X_RBR_EXPORT_KEY']) ? (string) wp_unslash($_SERVER['HTTP_X_RBR_EXPORT_KEY']) : '';
    return $sent !== '' && hash_equals(rbr_get_export_key(), $sent);
}

/**
 * Inhalt ohne den the_content-Filter rendern (Blöcke, Shortcodes, Absätze) – Passster würde sonst wieder das Formular einsetzen.
 */
function rbr_render_content($raw) {
    $html = function_exists('do_blocks') ? do_blocks($raw) : $raw;
    if (!function_exists('has_blocks') || !has_blocks($raw)) {
        $html = wpautop($html);
    }
    return do_shortcode($html);
}

/**
 * Bild-URLs aus <img src="..."> eines HTML-Inhalts.
 */
function rbr_extract_image_urls($html) {
    $urls = array();
    preg_match_all('/<img[^>]+src=["\']([^"\']+)["\']/i', (string) $html, $matches);
    foreach ($matches[1] ?? array() as $img_url) {
        if (filter_var($img_url, FILTER_VALIDATE_URL)) {
            $urls[] = $img_url;
        }
    }
    return $urls;
}

/**
 * Passster-Formulare im gerenderten Inhalt finden und den geschützten Inhalt dazu liefern:
 * - Bereich (data-area="ID"): Inhalt des Passster-Bereichs
 * - Shortcode [passster ...]Inhalt[/passster] ohne Bereich: der eingeschlossene Inhalt
 * Ohne Export-Schlüssel ist content = null (der Importer meldet das).
 */
function rbr_collect_protected_areas($post, $rendered, $authorized) {
    if (strpos($rendered, 'passster-form') === false) {
        return array();
    }

    // Eingeschlossene Inhalte aus [passster]...[/passster] in Reihenfolge
    $inline = array();
    if (preg_match_all('/' . get_shortcode_regex(array('passster', 'content_protector')) . '/s', $post->post_content, $shortcodes, PREG_SET_ORDER)) {
        foreach ($shortcodes as $sc) {
            $atts = shortcode_parse_atts($sc[3]);
            if (empty($atts['area']) && trim($sc[5]) !== '') {
                $inline[] = $sc[5];
            }
        }
    }

    $areas = array();
    preg_match_all('/<div class="passster-form"[^>]*>.*?<input[^>]*?data-area="(\d*)"[^>]*?data-protection="([a-z]*)"/s', $rendered, $forms, PREG_SET_ORDER);
    foreach ($forms as $form) {
        $area_id = intval($form[1]);
        $entry = array('area_id' => $area_id, 'title' => '', 'content' => null);
        if ($area_id > 0) {
            $area = get_post($area_id);
            $entry['title'] = $area ? $area->post_title : '';
            if ($authorized && $area) {
                $entry['content'] = rbr_render_content($area->post_content);
            }
        } elseif (!empty($inline)) {
            $raw = array_shift($inline);
            if ($authorized) {
                $entry['content'] = rbr_render_content($raw);
            }
        } elseif ($authorized) {
            // Ganzer Beitrag von Passster geschützt
            $entry['content'] = rbr_render_content($post->post_content);
        }
        $areas[] = $entry;
    }
    return $areas;
}

/**
 * Liefert Kategorien und Tags für einen bestimmten Beitrag.
 */
function rbr_get_post_taxonomies($data) {
    $post_id = intval($data['id']);
    $post = get_post($post_id);

    if (!$post || $post->post_status !== 'publish') {
        return new WP_Error('no_post', 'Beitrag nicht gefunden.', array('status' => 404));
    }

    $taxonomies = get_object_taxonomies('post');
    $terms = array();

    foreach ($taxonomies as $taxonomy) {
        $terms_list = get_the_terms($post_id, $taxonomy);
        if (!empty($terms_list) && !is_wp_error($terms_list)) {
            foreach ($terms_list as $term) {
                $terms[] = array(
                    'id'    => intval($term->term_id),
                    'name'  => $term->name,
                    'slug'  => $term->slug,
                    'type'  => $taxonomy,
                );
            }
        }
    }

    return rest_ensure_response(array(
        'post_id' => $post_id,
        'taxonomies' => $terms,
    ));
}

/**
 * Liefert alle Medien-Dateien (Attachments) der WordPress-Instanz.
 */
function rbr_get_all_media($request) {
    $per_page = rbr_sanitize_per_page($request['per_page']);

    $args = array(
        'post_type'      => 'attachment',
        'post_status'    => 'inherit',
        'numberposts'    => $per_page,
        'orderby'        => 'date',
        'order'          => 'ASC',
        'post_mime_type' => array('image/jpeg', 'image/png', 'image/gif', 'image/webp', 'image/svg+xml'),
    );

    $attachments = get_posts($args);
    $media_list = array();

    foreach ($attachments as $att) {
        $media_list[] = array(
            'id'       => intval($att->ID),
            'url'      => wp_get_attachment_url($att->ID),
            'title'    => $att->post_title,
            'alt'      => get_post_meta($att->ID, '_wp_attachment_image_alt', true),
            'mime'     => $att->post_mime_type,
            'date'     => mysql_to_rfc3339($att->post_date),
        );
    }

    return rest_ensure_response(array(
        'count' => count($media_list),
        'media' => $media_list,
    ));
}

/**
 * Liefert eine einzelne Medien-Datei anhand ihrer ID.
 */
function rbr_get_media_by_id($data) {
    $media_id = intval($data['id']);
    $attachment = get_post($media_id);

    if (!$attachment || $attachment->post_type !== 'attachment') {
        return new WP_Error('no_media', 'Medien-Datei nicht gefunden.', array('status' => 404));
    }

    return rest_ensure_response(array(
        'id'    => intval($attachment->ID),
        'url'   => wp_get_attachment_url($attachment->ID),
        'title' => $attachment->post_title,
        'alt'   => get_post_meta($attachment->ID, '_wp_attachment_image_alt', true),
        'mime'  => $attachment->post_mime_type,
        'date'  => mysql_to_rfc3339($attachment->post_date),
    ));
}

/**
 * Shortcode: [rbr_export] – Zeigt eine Export-Statistik im Frontend an.
 */
function rbr_export_shortcode($atts) {
    $atts = shortcode_atts(array(
        'post_type' => 'post',
    ), $atts, 'rbr_export');

    $count = wp_count_posts($atts['post_type']);
    $published = $count->publish ?? 0;

    return sprintf(
        '<div class="rbr-export-info"><p>Es gibt <strong>%d</strong> veröffentlichte %s-Beiträge, die über die REST-API exportiert werden können.</p></div>',
        intval($published),
        esc_html($atts['post_type'])
    );
}
add_shortcode('rbr_export', 'rbr_export_shortcode');

/**
 * Admin-Notiz: Plugin ist aktiv und bereit für den Export.
 */
add_action('admin_notices', function () {
    if (current_user_can('manage_options')) {
        echo '<div class="notice notice-info is-dismissible"><p>';
        printf(
            __('RBR Export to Ghost ist aktiv. <a href="%s">REST-API-Endpunkte</a> stehen unter <code>/wp-json/custom/v1/</code> zur Verfügung.', 'rbr-export-ghost'),
            admin_url('tools.php?page=rbr-export')
        );
        echo '</p></div>';
    }
});

/**
 * Seit 1.2.0: Werkzeuge → RBR Export zeigt den Export-Schlüssel für geschützte Inhalte.
 */
add_action('admin_menu', function () {
    add_management_page('RBR Export to Ghost', 'RBR Export', 'manage_options', 'rbr-export', 'rbr_export_admin_page');
});

function rbr_export_admin_page() {
    if (!current_user_can('manage_options')) {
        return;
    }
    if (isset($_POST['rbr_new_key']) && check_admin_referer('rbr_new_key')) {
        delete_option('rbr_export_key');
        echo '<div class="notice notice-success"><p>Neuer Export-Schlüssel erzeugt – bitte im WP-Import eintragen.</p></div>';
    }
    $fixed = defined('RBR_EXPORT_KEY') && RBR_EXPORT_KEY !== '';
    echo '<div class="wrap"><h1>RBR Export to Ghost</h1>';
    echo '<p>Geschützte Inhalte (Passster-Bereiche, Beiträge mit WordPress-Kennwort) und die E-Mail-Adressen der Kommentierenden liefert die Export-Schnittstelle nur mit diesem Schlüssel. ';
    echo 'Trage ihn im Extended Ghost Admin unter WP-Import → Einstellungen als „WordPress-Export-Schlüssel“ ein.</p>';
    echo '<p><input type="text" readonly class="regular-text code" style="width:28em" value="' . esc_attr(rbr_get_export_key()) . '" onclick="this.select()"></p>';
    if ($fixed) {
        echo '<p>Der Schlüssel ist in <code>wp-config.php</code> (RBR_EXPORT_KEY) festgelegt.</p>';
    } else {
        echo '<form method="post">';
        wp_nonce_field('rbr_new_key');
        echo '<p><button type="submit" name="rbr_new_key" value="1" class="button">Neuen Schlüssel erzeugen</button> (der alte gilt dann nicht mehr)</p></form>';
    }
    echo '</div>';
}

/**
 * CORS-Header erlauben (falls nötig für den C#-Importer)
 */
add_filter('rest_pre_serve_request', function ($served, $result, $request) {
    if (strpos($request->get_route(), 'custom/v1/') === 0) {
        header('Access-Control-Allow-Origin: *');
        header('Access-Control-Allow-Methods: GET, OPTIONS');
        header('Access-Control-Allow-Headers: Authorization, Content-Type, X-RBR-Export-Key');
    }
    return $served;
}, 10, 3);

add_action('rest_api_init', function () {
    // OPTIONS-Requests für CORS erlauben
    register_rest_route('custom/v1', '/cors', array(
        'methods'  => 'OPTIONS',
        'callback' => function () {
            return new WP_REST_Response(null, 200);
        },
        'permission_callback' => '__return_true',
    ));
});