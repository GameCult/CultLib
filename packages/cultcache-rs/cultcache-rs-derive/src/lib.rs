use proc_macro::TokenStream;
use quote::format_ident;
use quote::quote;
use syn::Data;
use syn::DeriveInput;
use syn::Fields;
use syn::LitInt;
use syn::LitStr;
use syn::Type;
use syn::parse_macro_input;

#[proc_macro_derive(DatabaseEntry, attributes(cultcache))]
pub fn derive_database_entry(input: TokenStream) -> TokenStream {
    let input = parse_macro_input!(input as DeriveInput);
    match database_entry_codec(input) {
        Ok(tokens) => tokens.into(),
        Err(error) => error.to_compile_error().into(),
    }
}

fn database_entry_codec(input: DeriveInput) -> syn::Result<proc_macro2::TokenStream> {
    let ident = input.ident.clone();
    let mut entry_type: Option<LitStr> = None;
    let mut schema_name: Option<LitStr> = None;
    let mut schema_version: Option<LitStr> = None;
    let mut global = false;
    let mut type_name: Option<LitStr> = None;
    let mut validate: Option<syn::Path> = None;

    for attribute in input
        .attrs
        .iter()
        .filter(|attr| attr.path().is_ident("cultcache"))
    {
        let parse_result = attribute.parse_nested_meta(|meta| {
            if meta.path.is_ident("type") {
                once(&entry_type, &meta, "type")?;
                entry_type = Some(meta.value()?.parse()?);
                Ok(())
            } else if meta.path.is_ident("schema") {
                once(&schema_name, &meta, "schema")?;
                schema_name = Some(meta.value()?.parse()?);
                Ok(())
            } else if meta.path.is_ident("version") {
                once(&schema_version, &meta, "version")?;
                let literal: LitStr = meta.value()?.parse()?;
                if literal.value().trim().is_empty() {
                    return Err(syn::Error::new_spanned(
                        &literal,
                        "#[cultcache(version = ...)] is not blank: it names a schema version",
                    ));
                }
                schema_version = Some(literal);
                Ok(())
            } else if meta.path.is_ident("type_name") {
                type_name = Some(parse_type_name(&meta, &type_name)?);
                Ok(())
            } else if meta.path.is_ident("validate") {
                validate = Some(parse_validate(&meta, &validate)?);
                Ok(())
            } else if meta.path.is_ident("global") {
                if global {
                    return Err(meta.error("repeated `global`: #[cultcache(global)] is given once"));
                }
                global = true;
                Ok(())
            } else {
                Err(meta.error("unsupported cultcache attribute"))
            }
        });
        parse_result?;
    }

    let Some(entry_type) = entry_type else {
        return Err(syn::Error::new_spanned(
            ident,
            "DatabaseEntry derive requires #[cultcache(type = \"...\")]",
        ));
    };
    let schema_name = schema_name.unwrap_or_else(|| LitStr::new(&ident.to_string(), ident.span()));

    let slots = named_slots(input.data, &ident, "DatabaseEntry")?;
    let codec = slot_codec(&ident, &slots, validate.as_ref());
    let type_name_impl = type_name_impl(&ident, type_name.as_ref());
    let member_rows = slots.iter().map(member_row);
    let name_member = slots.iter().find(|slot| slot.name).map(|slot| &slot.ident);
    let name_fn = name_member.map(|member| {
        quote! {
            fn cult_name(&self) -> ::std::option::Option<::std::string::String> {
                ::cultcache_rs::CultLookupValue::lookup_value(&self.#member)
            }
        }
    });
    let index_members: Vec<_> = slots.iter().filter_map(|slot| slot.index.as_ref().map(|alias| (alias, &slot.ident))).collect();
    let index_rows = index_members.iter().map(|(alias, member)| {
        quote! {
            (#alias, (|record: &Self| ::cultcache_rs::CultLookupValue::lookup_value(&record.#member))
                as fn(&Self) -> ::std::option::Option<::std::string::String>)
        }
    });
    let index_rows: Vec<_> = index_rows.collect();
    let schema_version_const = schema_version.as_ref().map(|version| {
        quote! { const SCHEMA_VERSION: ::std::option::Option<&'static str> = ::std::option::Option::Some(#version); }
    });
    let unique_indexes = (!index_rows.is_empty()).then(|| {
        quote! { const UNIQUE_INDEXES: &'static [::cultcache_rs::CultIndexMember<Self>] = &[#(#index_rows),*]; }
    });

    Ok(quote! {
        impl ::cultcache_rs::DatabaseEntry for #ident {
            const TYPE: &'static str = #entry_type;
            const SCHEMA_NAME: &'static str = #schema_name;
            #schema_version_const
            const GLOBAL: bool = #global;
            #unique_indexes
            #name_fn

            fn schema_members() -> ::std::vec::Vec<::cultcache_rs::SchemaCatalogMember> {
                ::std::vec![#(#member_rows),*]
            }
        }

        #type_name_impl

        #codec
    })
}

/// A named struct whose fields carry `#[cultcache(key = N)]`: the same positional
/// array a `DatabaseEntry` is, without the entry consts. The payload of a union arm,
/// or any nested record that crosses runtimes.
#[proc_macro_derive(CultSlots, attributes(cultcache))]
pub fn derive_cult_slots(input: TokenStream) -> TokenStream {
    let input = parse_macro_input!(input as DeriveInput);
    match cult_slots_codec(input) {
        Ok(tokens) => tokens.into(),
        Err(error) => error.to_compile_error().into(),
    }
}

fn cult_slots_codec(input: DeriveInput) -> syn::Result<proc_macro2::TokenStream> {
    let ident = input.ident.clone();
    if !input.generics.params.is_empty() {
        return Err(syn::Error::new_spanned(ident, "CultSlots derive does not support generics"));
    }
    let mut type_name: Option<LitStr> = None;
    let mut validate: Option<syn::Path> = None;
    for attribute in input
        .attrs
        .iter()
        .filter(|attr| attr.path().is_ident("cultcache"))
    {
        attribute.parse_nested_meta(|meta| {
            if meta.path.is_ident("type_name") {
                type_name = Some(parse_type_name(&meta, &type_name)?);
                Ok(())
            } else if meta.path.is_ident("validate") {
                validate = Some(parse_validate(&meta, &validate)?);
                Ok(())
            } else {
                Err(meta.error("unsupported cultcache attribute"))
            }
        })?;
    }
    let slots = named_slots(input.data, &ident, "CultSlots")?;
    let type_name_impl = type_name_impl(&ident, type_name.as_ref());
    let codec = slot_codec(&ident, &slots, validate.as_ref());
    Ok(quote! { #type_name_impl #codec })
}

/// An enum written as `[key, armSlots]`. Every variant carries `#[cultcache(key = N)]`
/// and is a unit (`[N, []]`) or a newtype over a type that serializes as an array.
/// A key the enum does not declare is a decode error; there is no catch-all arm.
#[proc_macro_derive(CultUnion, attributes(cultcache))]
pub fn derive_cult_union(input: TokenStream) -> TokenStream {
    let input = parse_macro_input!(input as DeriveInput);
    match union_codec(input) {
        Ok(tokens) => tokens.into(),
        Err(error) => error.to_compile_error().into(),
    }
}

/// The largest array16 length: a slot record is written as a dense array, so a key above it would
/// make every encode allocate and write an unbounded run of nils. Every runtime and the C# catalog
/// refuse the same domain.
const MAX_SLOT_KEY: usize = 65535;

fn named_slots(data: Data, ident: &syn::Ident, owner: &str) -> syn::Result<Vec<CultCacheSlot>> {
    let fields = match data {
        Data::Struct(data) => match data.fields {
            Fields::Named(fields) => fields.named,
            _ => {
                return Err(syn::Error::new_spanned(
                    ident,
                    format!("{owner} derive requires a named struct"),
                ));
            }
        },
        _ => {
            return Err(syn::Error::new_spanned(
                ident,
                format!("{owner} derive requires a struct"),
            ));
        }
    };

    let mut slots: Vec<CultCacheSlot> = Vec::new();
    for field in fields {
        let Some(field_ident) = field.ident else {
            return Err(syn::Error::new_spanned(
                field.ty,
                format!("{owner} derive requires named fields"),
            ));
        };
        let mut key: Option<usize> = None;
        let mut default = DefaultKind::None;
        let mut bytes = false;
        let mut name = false;
        let mut index: Option<String> = None;
        let mut type_name: Option<LitStr> = None;
        for attribute in field
            .attrs
            .iter()
            .filter(|attr| attr.path().is_ident("cultcache"))
        {
            attribute.parse_nested_meta(|meta| {
                if meta.path.is_ident("key") {
                    once(&key, &meta, "key")?;
                    let value: LitInt = meta.value()?.parse()?;
                    let slot: usize = value.base10_parse()?;
                    if slot > MAX_SLOT_KEY {
                        return Err(syn::Error::new_spanned(
                            &value,
                            format!("{owner} slot key {slot} is outside 0..={MAX_SLOT_KEY}"),
                        ));
                    }
                    key = Some(slot);
                    Ok(())
                } else if meta.path.is_ident("default") {
                    if default.is_some() {
                        return Err(meta.error("repeated `default`: #[cultcache(default)] is given once"));
                    }
                    if meta.input.peek(syn::Token![=]) {
                        let literal: LitStr = meta.value()?.parse()?;
                        if literal.value().trim().is_empty() {
                            return Err(syn::Error::new_spanned(
                                &literal,
                                "#[cultcache(default = ...)] is not blank: it names a default function",
                            ));
                        }
                        let path = literal.parse::<syn::Path>().map_err(|err| {
                            syn::Error::new_spanned(
                                &literal,
                                format!("#[cultcache(default = ...)] must be a Rust path: {err}"),
                            )
                        })?;
                        default = DefaultKind::Fn(path);
                    } else {
                        default = DefaultKind::Trait;
                    }
                    Ok(())
                } else if meta.path.is_ident("bytes") {
                    bytes = true;
                    Ok(())
                } else if owner == "DatabaseEntry" && meta.path.is_ident("name") {
                    if name {
                        return Err(meta.error("repeated `name`: #[cultcache(name)] is given once"));
                    }
                    name = true;
                    Ok(())
                } else if owner == "DatabaseEntry" && meta.path.is_ident("type_name") {
                    type_name = Some(parse_type_name(&meta, &type_name)?);
                    Ok(())
                } else if owner == "DatabaseEntry" && meta.path.is_ident("index") {
                    once(&index, &meta, "index")?;
                    // A bare `index`, or an alias that is blank, names the field itself.
                    let alias = if meta.input.peek(syn::Token![=]) {
                        meta.value()?.parse::<LitStr>()?.value()
                    } else {
                        String::new()
                    };
                    index = Some(if alias.trim().is_empty() { field_ident.to_string() } else { alias });
                    Ok(())
                } else {
                    Err(meta.error("unsupported field cultcache attribute"))
                }
            })?;
        }
        let Some(key) = key else {
            return Err(syn::Error::new_spanned(
                field_ident,
                format!("{owner} fields require #[cultcache(key = N)]"),
            ));
        };
        if slots.iter().any(|slot| slot.key == key) {
            return Err(syn::Error::new_spanned(
                field_ident,
                format!("duplicate {owner} slot {key}"),
            ));
        }
        slots.push(CultCacheSlot {
            key,
            ident: field_ident,
            ty: field.ty,
            default,
            bytes,
            name,
            index,
            type_name: type_name.map(|literal| literal.value()),
        });
    }
    if let Some(second) = slots.iter().filter(|slot| slot.name).nth(1) {
        return Err(syn::Error::new_spanned(
            &second.ident,
            format!("{owner} declares #[cultcache(name)] on more than one member; a record has one name"),
        ));
    }
    for (position, slot) in slots.iter().enumerate() {
        let Some(alias) = &slot.index else { continue };
        if let Some(first) = slots[..position].iter().find(|earlier| earlier.index.as_ref() == Some(alias)) {
            return Err(syn::Error::new_spanned(
                &slot.ident,
                format!(
                    "{owner} members {} and {} both declare index alias \"{alias}\"; an index alias must name one member",
                    first.ident, slot.ident
                ),
            ));
        }
    }
    slots.sort_by_key(|slot| slot.key);
    Ok(slots)
}

/// The one slot generator: Serialize as a positional array with nil gaps, Deserialize
/// by slot with the `default` and `bytes` attributes.
fn slot_codec(ident: &syn::Ident, slots: &[CultCacheSlot], validate: Option<&syn::Path>) -> proc_macro2::TokenStream {
    let max_slot = slots.iter().map(|slot| slot.key).max().unwrap_or(0);

    let serialize_elements = (0..=max_slot).map(|slot| {
        if let Some(field) = slots.iter().find(|field| field.key == slot) {
            let field_ident = &field.ident;
            if field.bytes {
                quote! {
                    tuple.serialize_element(::serde_bytes::Bytes::new(&self.#field_ident))?;
                }
            } else {
                quote! {
                    tuple.serialize_element(&self.#field_ident)?;
                }
            }
        } else {
            quote! {
                tuple.serialize_element(&())?;
            }
        }
    });

    let option_declarations = slots.iter().map(|field| {
        let variable = format_ident!("slot_{}", field.key);
        let ty = &field.ty;
        if field.bytes {
            quote! {
                let mut #variable: ::std::option::Option<::cultcache_rs::BinBytes> = ::std::option::Option::None;
            }
        } else {
            quote! {
                let mut #variable: ::std::option::Option<#ty> = ::std::option::Option::None;
            }
        }
    });

    let deserialize_match_arms = (0..=max_slot).map(|slot| {
        if let Some(field) = slots.iter().find(|field| field.key == slot) {
            let variable = format_ident!("slot_{}", field.key);
            let ty = &field.ty;
            if field.bytes {
                quote! {
                    #slot => {
                        #variable = seq.next_element::<::cultcache_rs::BinBytes>()?;
                    }
                }
            } else {
                quote! {
                    #slot => {
                        #variable = seq.next_element::<#ty>()?;
                    }
                }
            }
        } else {
            quote! {
                #slot => {
                    let _ = seq.next_element::<::serde::de::IgnoredAny>()?;
                }
            }
        }
    });

    let build_fields = slots.iter().map(|field| {
        let field_ident = &field.ident;
        let variable = format_ident!("slot_{}", field.key);
        match (field.bytes, &field.default) {
            (true, DefaultKind::Trait) => quote! {
                #field_ident: #variable.unwrap_or_default().into_vec()
            },
            (true, DefaultKind::Fn(default_fn)) => quote! {
                #field_ident: #variable.map(::cultcache_rs::BinBytes::into_vec).unwrap_or_else(#default_fn)
            },
            (true, DefaultKind::None) => {
                let field_name = field_ident.to_string();
                quote! {
                    #field_ident: #variable.ok_or_else(|| ::serde::de::Error::missing_field(#field_name))?.into_vec()
                }
            }
            (false, DefaultKind::Trait) => quote! {
                #field_ident: #variable.unwrap_or_default()
            },
            (false, DefaultKind::Fn(default_fn)) => quote! {
                #field_ident: #variable.unwrap_or_else(#default_fn)
            },
            (false, DefaultKind::None) => {
                let field_name = field_ident.to_string();
                quote! {
                    #field_ident: #variable.ok_or_else(|| ::serde::de::Error::missing_field(#field_name))?
                }
            }
        }
    });

    let finish = match validate {
        Some(validate_fn) => quote! {
            let __value = deserializer.deserialize_tuple(#max_slot + 1, __CultCacheVisitor)?;
            #validate_fn(__value).map_err(::serde::de::Error::custom)
        },
        None => quote! {
            deserializer.deserialize_tuple(#max_slot + 1, __CultCacheVisitor)
        },
    };

    quote! {
        const _: () = ::core::assert!(
            ::core::mem::size_of::<#ident>() <= ::cultcache_rs::MAX_RECORD_INLINE_BYTES,
            "a CultCache record is at most cultcache_rs::MAX_RECORD_INLINE_BYTES bytes inline; box its largest slot"
        );

        impl ::cultcache_rs::SlotRecord for #ident {
            fn __slots_array() {}
        }

        impl ::serde::Serialize for #ident {
            fn serialize<__S>(&self, serializer: __S) -> ::std::result::Result<__S::Ok, __S::Error>
            where
                __S: ::serde::Serializer,
            {
                use ::serde::ser::SerializeTuple;
                let mut tuple = serializer.serialize_tuple(#max_slot + 1)?;
                #(#serialize_elements)*
                tuple.end()
            }
        }

        impl<'de> ::serde::Deserialize<'de> for #ident {
            fn deserialize<__D>(deserializer: __D) -> ::std::result::Result<Self, __D::Error>
            where
                __D: ::serde::Deserializer<'de>,
            {
                struct __CultCacheVisitor;

                impl<'de> ::serde::de::Visitor<'de> for __CultCacheVisitor {
                    type Value = #ident;

                    fn expecting(&self, formatter: &mut ::std::fmt::Formatter) -> ::std::fmt::Result {
                        formatter.write_str(concat!("a CultCache array for ", stringify!(#ident)))
                    }

                    fn visit_seq<__A>(self, mut seq: __A) -> ::std::result::Result<Self::Value, __A::Error>
                    where
                        __A: ::serde::de::SeqAccess<'de>,
                    {
                        let __ticket = ::cultcache_rs::__enter_slots();
                        #(#option_declarations)*
                        let mut index = 0usize;
                        while index <= #max_slot {
                            match index {
                                #(#deserialize_match_arms)*
                                _ => unreachable!(),
                            }
                            index += 1;
                        }
                        // The slots past the declared ones are skipped and counted: the decode entry marks the record
                        // that carried them read-only.
                        let mut __extra = 0usize;
                        while seq.next_element::<::serde::de::IgnoredAny>()?.is_some() {
                            __extra += 1;
                        }
                        if __extra > 0 {
                            ::cultcache_rs::__note_unread_slots(__ticket, stringify!(#ident), #max_slot + 1 + __extra, #max_slot + 1);
                        }
                        Ok(#ident {
                            #(#build_fields),*
                        })
                    }
                }

                #finish
            }
        }
    }
}

/// An attribute names each thing once; a second `key = N` would silently win otherwise.
/// `type_name = "..."`, once and not blank: the C# type name a catalog row carries.
fn parse_type_name<T>(meta: &syn::meta::ParseNestedMeta, seen: &Option<T>) -> syn::Result<LitStr> {
    once(seen, meta, "type_name")?;
    let literal: LitStr = meta.value()?.parse()?;
    if literal.value().trim().is_empty() {
        return Err(syn::Error::new_spanned(&literal, "#[cultcache(type_name = ...)] is not blank: it names a C# type"));
    }
    Ok(literal)
}

/// `validate = "path::to::fn"`, once and a non-blank Rust path.
fn parse_validate(meta: &syn::meta::ParseNestedMeta, seen: &Option<syn::Path>) -> syn::Result<syn::Path> {
    once(seen, meta, "validate")?;
    let literal: LitStr = meta.value()?.parse()?;
    if literal.value().trim().is_empty() {
        return Err(syn::Error::new_spanned(
            &literal,
            "#[cultcache(validate = ...)] is not blank: it names a validation function",
        ));
    }
    literal.parse::<syn::Path>().map_err(|err| {
        syn::Error::new_spanned(
            &literal,
            format!("#[cultcache(validate = ...)] must be a Rust path: {err}"),
        )
    })
}

/// The type-level attributes of a CultSlots struct or CultUnion enum: `type_name` only.
fn type_level_type_name(attrs: &[syn::Attribute]) -> syn::Result<Option<LitStr>> {
    let mut type_name: Option<LitStr> = None;
    for attribute in attrs.iter().filter(|attr| attr.path().is_ident("cultcache")) {
        attribute.parse_nested_meta(|meta| {
            if meta.path.is_ident("type_name") {
                type_name = Some(parse_type_name(&meta, &type_name)?);
                Ok(())
            } else {
                Err(meta.error("unsupported cultcache attribute"))
            }
        })?;
    }
    Ok(type_name)
}

/// `impl CultTypeName` for a type that was given `type_name`; nothing otherwise.
fn type_name_impl(ident: &syn::Ident, type_name: Option<&LitStr>) -> proc_macro2::TokenStream {
    match type_name {
        Some(name) => quote! {
            impl ::cultcache_rs::CultTypeName for #ident {
                fn cult_type_name() -> ::std::string::String {
                    ::std::string::String::from(#name)
                }
            }
        },
        None => proc_macro2::TokenStream::new(),
    }
}

/// The member name C# declares for a Rust field: the ident without `r#`, each `_` part's first letter upper-cased.
fn member_name(ident: &syn::Ident) -> String {
    let raw = ident.to_string();
    let raw = raw.strip_prefix("r#").unwrap_or(&raw);
    raw.split('_')
        .map(|part| {
            let mut chars = part.chars();
            match chars.next() {
                Some(first) => first.to_uppercase().chain(chars).collect::<String>(),
                None => String::new(),
            }
        })
        .collect()
}

/// One catalog row for a slot: the explicit `type_name`, `System.Byte[]` for `bytes`, else what the field type names.
fn member_row(slot: &CultCacheSlot) -> proc_macro2::TokenStream {
    let key = slot.key as u32;
    let name = member_name(&slot.ident);
    let ty = &slot.ty;
    let type_name = if let Some(explicit) = &slot.type_name {
        quote! { ::std::string::String::from(#explicit) }
    } else if slot.bytes {
        quote! { ::std::string::String::from("System.Byte[]") }
    } else {
        quote! {{
            use ::cultcache_rs::__NamedType as _;
            use ::cultcache_rs::__UnnamedType as _;
            (&&::cultcache_rs::__TypeNameProbe::<#ty>::new()).__cult_type_name()
        }}
    };
    let is_name = slot.name;
    let alias = match &slot.index {
        Some(alias) => quote! { ::std::option::Option::Some(::std::string::String::from(#alias)) },
        None => quote! { ::std::option::Option::None },
    };
    quote! {
        ::cultcache_rs::SchemaCatalogMember {
            slot: #key,
            member_name: ::std::string::String::from(#name),
            type_name: #type_name,
            is_reference: false,
            is_many: false,
            target_schema_name: ::std::option::Option::None,
            is_name: #is_name,
            index_alias: #alias,
        }
    }
}

fn once<T>(seen: &Option<T>, meta: &syn::meta::ParseNestedMeta, name: &str) -> syn::Result<()> {
    if seen.is_some() {
        return Err(meta.error(format!("repeated `{name}`: #[cultcache({name} = ...)] is given once")));
    }
    Ok(())
}

/// An arm key is the reference's Int32, negatives included: `key = 5` or `key = -1`.
fn arm_key(meta: &syn::meta::ParseNestedMeta) -> syn::Result<i32> {
    let expr: syn::Expr = meta.value()?.parse()?;
    let (negative, literal) = match expr {
        syn::Expr::Lit(syn::ExprLit { lit: syn::Lit::Int(literal), .. }) => (false, literal),
        syn::Expr::Unary(syn::ExprUnary { op: syn::UnOp::Neg(_), expr, .. }) => match *expr {
            syn::Expr::Lit(syn::ExprLit { lit: syn::Lit::Int(literal), .. }) => (true, literal),
            other => return Err(syn::Error::new_spanned(other, "a CultUnion arm key is an integer literal")),
        },
        other => return Err(syn::Error::new_spanned(other, "a CultUnion arm key is an integer literal")),
    };
    let magnitude: i128 = literal.base10_parse()?;
    let value = if negative { -magnitude } else { magnitude };
    i32::try_from(value)
        .map_err(|_| syn::Error::new_spanned(&literal, format!("CultUnion arm key {value} is outside Int32")))
}

enum DefaultKind {
    None,
    Trait,
    Fn(syn::Path),
}

impl DefaultKind {
    fn is_some(&self) -> bool {
        !matches!(self, Self::None)
    }
}

struct CultCacheSlot {
    key: usize,
    ident: syn::Ident,
    ty: Type,
    default: DefaultKind,
    bytes: bool,
    /// `#[cultcache(name)]`: the member `get_by_name` finds the record by.
    name: bool,
    /// `#[cultcache(index)]` or `#[cultcache(index = "alias")]`: a unique lookup. Within one type no two records hold one
    /// non-blank value of the alias; `get_by_index` finds the record by it.
    index: Option<String>,
    /// `#[cultcache(type_name = "...")]`: the C# type name this member's catalog row carries.
    type_name: Option<String>,
}

fn union_codec(input: DeriveInput) -> syn::Result<proc_macro2::TokenStream> {
    let ident = input.ident.clone();
    if !input.generics.params.is_empty() {
        return Err(syn::Error::new_spanned(
            ident,
            "CultUnion derive does not support generics",
        ));
    }
    let type_name = type_level_type_name(&input.attrs)?;
    let type_name_impl = type_name_impl(&ident, type_name.as_ref());
    let Data::Enum(data) = input.data else {
        return Err(syn::Error::new_spanned(ident, "CultUnion derive requires an enum"));
    };
    if data.variants.is_empty() {
        return Err(syn::Error::new_spanned(ident, "CultUnion derive requires at least one variant"));
    }

    struct Arm {
        key: i32,
        ident: syn::Ident,
        payload: Option<Type>,
    }
    let mut arms: Vec<Arm> = Vec::new();
    for variant in data.variants {
        let mut key: Option<i32> = None;
        for attribute in variant
            .attrs
            .iter()
            .filter(|attr| attr.path().is_ident("cultcache"))
        {
            attribute.parse_nested_meta(|meta| {
                if meta.path.is_ident("key") {
                    once(&key, &meta, "key")?;
                    key = Some(arm_key(&meta)?);
                    Ok(())
                } else {
                    Err(meta.error("unsupported variant cultcache attribute"))
                }
            })?;
        }
        let Some(key) = key else {
            return Err(syn::Error::new_spanned(
                &variant.ident,
                "CultUnion variants require #[cultcache(key = N)]",
            ));
        };
        if arms.iter().any(|arm| arm.key == key) {
            return Err(syn::Error::new_spanned(
                &variant.ident,
                format!("duplicate CultUnion key {key}"),
            ));
        }
        let payload = match variant.fields {
            Fields::Unit => None,
            Fields::Unnamed(fields) if fields.unnamed.len() == 1 => {
                Some(fields.unnamed.into_iter().next().expect("one field").ty)
            }
            _ => {
                return Err(syn::Error::new_spanned(
                    &variant.ident,
                    "a CultUnion variant is a unit or a newtype: use a newtype over a #[derive(CultSlots)] struct",
                ));
            }
        };
        arms.push(Arm {
            key,
            ident: variant.ident,
            payload,
        });
    }

    let enum_name = ident.to_string();
    let mut declared_keys: Vec<i32> = arms.iter().map(|arm| arm.key).collect();
    declared_keys.sort_unstable();
    let declared = declared_keys.iter().map(i32::to_string).collect::<Vec<_>>().join(", ");
    let unknown_message = format!("unknown arm key {{}} for union {enum_name}; declared keys: {declared}");
    let arity_message = format!("union {enum_name} is not a [key, slots] pair");
    let non_integer_message = format!("union {enum_name} has a non-integer arm key; declared keys: {declared}");
    let nil_slots_message = format!("union {enum_name} arm {{}} has nil slots; declared keys: {declared}");
    let out_of_range_message = format!("union {enum_name} has an arm key outside Int32; declared keys: {declared}");
    let payload_checks = arms.iter().filter_map(|arm| arm.payload.as_ref()).map(|ty| {
        quote! { assert_slot_record::<#ty>(); }
    });

    let serialize_arms = arms.iter().map(|arm| {
        let variant = &arm.ident;
        let key = arm.key;
        if arm.payload.is_some() {
            quote! {
                Self::#variant(arm) => {
                    tuple.serialize_element(&#key)?;
                    tuple.serialize_element(arm)?;
                }
            }
        } else {
            quote! {
                Self::#variant => {
                    tuple.serialize_element(&#key)?;
                    tuple.serialize_element(&[(); 0])?;
                }
            }
        }
    });

    let deserialize_arms = arms.iter().map(|arm| {
        let variant = &arm.ident;
        let key = arm.key;
        if let Some(ty) = &arm.payload {
            quote! {
                #key => {
                    // A nil in the slots position is not an empty record.
                    match seq.next_element::<::std::option::Option<#ty>>()? {
                        ::std::option::Option::Some(::std::option::Option::Some(arm)) => #ident::#variant(arm),
                        ::std::option::Option::Some(::std::option::Option::None) => {
                            return ::std::result::Result::Err(::serde::de::Error::custom(
                                format!(#nil_slots_message, #key),
                            ));
                        }
                        ::std::option::Option::None => {
                            return ::std::result::Result::Err(::serde::de::Error::custom(#arity_message));
                        }
                    }
                }
            }
        } else {
            quote! {
                #key => {
                    match seq
                        .next_element::<::std::option::Option<::cultcache_rs::__UnitArmSlots>>()
                        .map_err(|_| ::serde::de::Error::custom(#arity_message))?
                    {
                        ::std::option::Option::Some(::std::option::Option::Some(slots)) => {
                            slots.note(stringify!(#variant));
                            #ident::#variant
                        }
                        ::std::option::Option::Some(::std::option::Option::None) => {
                            return ::std::result::Result::Err(::serde::de::Error::custom(
                                format!(#nil_slots_message, #key),
                            ));
                        }
                        ::std::option::Option::None => {
                            return ::std::result::Result::Err(::serde::de::Error::custom(#arity_message));
                        }
                    }
                }
            }
        }
    });

    Ok(quote! {
        #type_name_impl

        const _: () = ::core::assert!(
            ::core::mem::size_of::<#ident>() <= ::cultcache_rs::MAX_RECORD_INLINE_BYTES,
            "a CultCache record is at most cultcache_rs::MAX_RECORD_INLINE_BYTES bytes inline; box its largest slot"
        );

        // An arm is a slots array: a newtype over anything else is refused here, by the
        // trait the CultSlots and DatabaseEntry derives implement.
        const _: fn() = || {
            #[allow(dead_code)]
            fn assert_slot_record<T: ::cultcache_rs::SlotRecord>() {}
            #(#payload_checks)*
        };

        impl ::serde::Serialize for #ident {
            fn serialize<__S>(&self, serializer: __S) -> ::std::result::Result<__S::Ok, __S::Error>
            where
                __S: ::serde::Serializer,
            {
                use ::serde::ser::SerializeTuple;
                let mut tuple = serializer.serialize_tuple(2)?;
                match self {
                    #(#serialize_arms)*
                }
                tuple.end()
            }
        }

        impl<'de> ::serde::Deserialize<'de> for #ident {
            fn deserialize<__D>(deserializer: __D) -> ::std::result::Result<Self, __D::Error>
            where
                __D: ::serde::Deserializer<'de>,
            {
                // The reference classifies the key before the arm: an integer in Int32, an
                // integer outside it, or not an integer. No input value is kept or echoed.
                enum __ArmKey {
                    Int(i64),
                    OutOfRange,
                    NonInteger,
                }
                struct __ArmKeyProbe(__ArmKey);
                struct __ArmKeyVisitor;

                impl<'de> ::serde::de::Visitor<'de> for __ArmKeyVisitor {
                    type Value = __ArmKeyProbe;

                    fn expecting(&self, formatter: &mut ::std::fmt::Formatter) -> ::std::fmt::Result {
                        formatter.write_str("an integer arm key")
                    }

                    fn visit_i64<__E>(self, value: i64) -> ::std::result::Result<Self::Value, __E> {
                        Ok(__ArmKeyProbe(__ArmKey::Int(value)))
                    }

                    fn visit_u64<__E>(self, value: u64) -> ::std::result::Result<Self::Value, __E> {
                        Ok(__ArmKeyProbe(match i64::try_from(value) {
                            Ok(value) => __ArmKey::Int(value),
                            Err(_) => __ArmKey::OutOfRange,
                        }))
                    }

                    fn visit_bool<__E>(self, _: bool) -> ::std::result::Result<Self::Value, __E> {
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }

                    fn visit_f64<__E>(self, _: f64) -> ::std::result::Result<Self::Value, __E> {
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }

                    fn visit_str<__E>(self, _: &str) -> ::std::result::Result<Self::Value, __E> {
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }

                    fn visit_bytes<__E>(self, _: &[u8]) -> ::std::result::Result<Self::Value, __E> {
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }

                    fn visit_unit<__E>(self) -> ::std::result::Result<Self::Value, __E> {
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }

                    fn visit_none<__E>(self) -> ::std::result::Result<Self::Value, __E> {
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }

                    fn visit_some<__D>(self, deserializer: __D) -> ::std::result::Result<Self::Value, __D::Error>
                    where
                        __D: ::serde::Deserializer<'de>,
                    {
                        <::serde::de::IgnoredAny as ::serde::Deserialize>::deserialize(deserializer)?;
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }

                    // A MessagePack ext value (fixext, timestamp, ext8) reaches the visitor here.
                    fn visit_newtype_struct<__D>(self, deserializer: __D) -> ::std::result::Result<Self::Value, __D::Error>
                    where
                        __D: ::serde::Deserializer<'de>,
                    {
                        <::serde::de::IgnoredAny as ::serde::Deserialize>::deserialize(deserializer)?;
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }

                    fn visit_seq<__A>(self, mut seq: __A) -> ::std::result::Result<Self::Value, __A::Error>
                    where
                        __A: ::serde::de::SeqAccess<'de>,
                    {
                        while seq.next_element::<::serde::de::IgnoredAny>()?.is_some() {}
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }

                    fn visit_map<__A>(self, mut map: __A) -> ::std::result::Result<Self::Value, __A::Error>
                    where
                        __A: ::serde::de::MapAccess<'de>,
                    {
                        while map.next_entry::<::serde::de::IgnoredAny, ::serde::de::IgnoredAny>()?.is_some() {}
                        Ok(__ArmKeyProbe(__ArmKey::NonInteger))
                    }
                }

                impl<'de> ::serde::Deserialize<'de> for __ArmKeyProbe {
                    fn deserialize<__D>(deserializer: __D) -> ::std::result::Result<Self, __D::Error>
                    where
                        __D: ::serde::Deserializer<'de>,
                    {
                        deserializer.deserialize_any(__ArmKeyVisitor)
                    }
                }

                struct __CultUnionVisitor;

                impl<'de> ::serde::de::Visitor<'de> for __CultUnionVisitor {
                    type Value = #ident;

                    fn expecting(&self, formatter: &mut ::std::fmt::Formatter) -> ::std::fmt::Result {
                        formatter.write_str(concat!("a [key, slots] pair for union ", stringify!(#ident)))
                    }

                    fn visit_seq<__A>(self, mut seq: __A) -> ::std::result::Result<Self::Value, __A::Error>
                    where
                        __A: ::serde::de::SeqAccess<'de>,
                    {
                        if seq.size_hint().is_some_and(|len| len != 2) {
                            return ::std::result::Result::Err(::serde::de::Error::custom(#arity_message));
                        }
                        let key = match seq
                            .next_element::<__ArmKeyProbe>()
                            .map_err(|_| ::serde::de::Error::custom(#arity_message))?
                            .ok_or_else(|| ::serde::de::Error::custom(#arity_message))?
                            .0
                        {
                            __ArmKey::Int(wide) => match i32::try_from(wide) {
                                Ok(key) => key,
                                Err(_) => {
                                    return ::std::result::Result::Err(::serde::de::Error::custom(#out_of_range_message));
                                }
                            },
                            __ArmKey::OutOfRange => {
                                return ::std::result::Result::Err(::serde::de::Error::custom(#out_of_range_message));
                            }
                            __ArmKey::NonInteger => {
                                return ::std::result::Result::Err(::serde::de::Error::custom(#non_integer_message));
                            }
                        };
                        let value = match key {
                            #(#deserialize_arms)*
                            other => {
                                return ::std::result::Result::Err(::serde::de::Error::custom(
                                    format!(#unknown_message, other),
                                ));
                            }
                        };
                        if seq.next_element::<::serde::de::IgnoredAny>()?.is_some() {
                            return ::std::result::Result::Err(::serde::de::Error::custom(#arity_message));
                        }
                        Ok(value)
                    }
                }

                deserializer.deserialize_tuple(2, __CultUnionVisitor)
            }
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn union_error(source: &str) -> String {
        let input: DeriveInput = syn::parse_str(source).expect("the fixture parses");
        union_codec(input).expect_err("the fixture is refused").to_string()
    }

    fn slots_error(source: &str) -> String {
        let input: DeriveInput = syn::parse_str(source).expect("the fixture parses");
        let Err(error) = named_slots(input.data, &input.ident, "CultSlots") else {
            panic!("the fixture is refused");
        };
        error.to_string()
    }

    fn union_ok(source: &str) {
        let input: DeriveInput = syn::parse_str(source).expect("the fixture parses");
        union_codec(input).expect("the fixture is accepted");
    }

    // Keys other than 0 throughout, so a default of 0 cannot stand in for a missing key.
    #[test]
    fn a_variant_without_a_key_is_refused_for_that_reason() {
        let message = union_error("enum E { #[cultcache(key = 4)] A(Arm), B }");
        assert!(message.contains("require #[cultcache(key = N)]"), "{message}");
        let message = union_error("enum E { B, #[cultcache(key = 4)] A(Arm) }");
        assert!(message.contains("require #[cultcache(key = N)]"), "{message}");
    }

    #[test]
    fn two_variants_with_one_key_are_refused_for_that_reason() {
        let message = union_error("enum E { #[cultcache(key = 4)] A(Arm), #[cultcache(key = 4)] B }");
        assert!(message.contains("duplicate CultUnion key 4"), "{message}");
        let message = union_error("enum E { #[cultcache(key = 0x4)] A(Arm), #[cultcache(key = 4)] B }");
        assert!(message.contains("duplicate CultUnion key 4"), "{message}");
    }

    #[test]
    fn a_repeated_key_attribute_is_refused_on_a_variant_and_on_a_field() {
        for source in [
            "enum E { #[cultcache(key = 7)] #[cultcache(key = 0)] A(Arm) }",
            "enum E { #[cultcache(key = 7, key = 0)] A(Arm) }",
        ] {
            let message = union_error(source);
            assert!(message.contains("repeated `key`"), "{source}: {message}");
        }
        for source in [
            "struct S { #[cultcache(key = 7)] #[cultcache(key = 0)] a: String }",
            "struct S { #[cultcache(key = 7, key = 0)] a: String }",
        ] {
            let message = slots_error(source);
            assert!(message.contains("repeated `key`"), "{source}: {message}");
        }
    }

    #[test]
    fn a_duplicate_slot_is_refused_for_that_reason() {
        let message = slots_error("struct S { #[cultcache(key = 3)] a: String, #[cultcache(key = 3)] b: String }");
        assert!(message.contains("duplicate CultSlots slot 3"), "{message}");
    }

    #[test]
    fn a_field_without_a_key_is_refused_for_that_reason() {
        let message = slots_error("struct S { #[cultcache(key = 3)] a: String, b: String }");
        assert!(message.contains("fields require #[cultcache(key = N)]"), "{message}");
    }

    #[test]
    fn struct_multi_field_and_generic_variants_are_refused_for_their_reasons() {
        let message = union_error("enum E { #[cultcache(key = 4)] A { id: String } }");
        assert!(message.contains("use a newtype over a #[derive(CultSlots)] struct"), "{message}");
        let message = union_error("enum E { #[cultcache(key = 4)] A(Arm, Arm) }");
        assert!(message.contains("use a newtype over a #[derive(CultSlots)] struct"), "{message}");
        let message = union_error("enum E<T> { #[cultcache(key = 4)] A(Arm), #[cultcache(key = 5)] B(T) }");
        assert!(message.contains("does not support generics"), "{message}");
    }

    // The arm key domain is the reference's Int32: negatives declare, Int32::MAX declares,
    // one past it is a compile error.
    #[test]
    fn the_arm_key_domain_is_int32() {
        union_ok("enum E { #[cultcache(key = -1)] A(Arm), #[cultcache(key = 2147483647)] B, #[cultcache(key = -2147483648)] C }");
        for source in [
            "enum E { #[cultcache(key = 2147483648)] A(Arm) }",
            "enum E { #[cultcache(key = -2147483649)] A(Arm) }",
            "enum E { #[cultcache(key = 4294967296)] A(Arm) }",
        ] {
            let message = union_error(source);
            assert!(message.contains("outside Int32"), "{source}: {message}");
        }
        let message = union_error("enum E { #[cultcache(key = \"1\")] A(Arm) }");
        assert!(message.contains("integer literal"), "{message}");
    }
    fn entry_result(source: &str) -> syn::Result<proc_macro2::TokenStream> {
        database_entry_codec(syn::parse_str(source).expect("the fixture parses"))
    }

    fn slots_result(source: &str) -> syn::Result<proc_macro2::TokenStream> {
        cult_slots_codec(syn::parse_str(source).expect("the fixture parses"))
    }

    // Each attribute names a thing once; the second would silently win otherwise.
    #[test]
    fn a_repeated_type_or_schema_attribute_is_refused_for_that_reason() {
        for source in [
            "#[cultcache(type = \"a.one\")] #[cultcache(type = \"a.two\")] struct S { #[cultcache(key = 0)] id: String }",
            "#[cultcache(type = \"a.one\", type = \"a.two\")] struct S { #[cultcache(key = 0)] id: String }",
            "#[cultcache(type = \"a.one\", schema = \"s.one\")] #[cultcache(schema = \"s.two\")] struct S { #[cultcache(key = 0)] id: String }",
            "#[cultcache(type = \"a.one\", schema = \"s.one\", schema = \"s.two\")] struct S { #[cultcache(key = 0)] id: String }",
        ] {
            let message = entry_result(source).expect_err(source).to_string();
            assert!(message.contains("repeated `type`") || message.contains("repeated `schema`"), "{source}: {message}");
        }
        entry_result("#[cultcache(type = \"a.one\", schema = \"s.one\")] struct S { #[cultcache(key = 0)] id: String }")
            .expect("one type and one schema are accepted");
    }

    #[test]
    fn a_generic_slots_struct_and_a_missing_type_are_refused_for_their_reasons() {
        let message = slots_result("struct S<T> { #[cultcache(key = 0)] id: T }").unwrap_err().to_string();
        assert!(message.contains("does not support generics"), "{message}");
        let message = entry_result("struct S { #[cultcache(key = 0)] id: String }").unwrap_err().to_string();
        assert!(message.contains("requires #[cultcache(type"), "{message}");
    }

    // A slot record is a dense array: keys stop at the largest array16 length.
    #[test]
    fn the_slot_key_domain_ends_at_65535() {
        slots_error_free("struct S { #[cultcache(key = 0)] a: String, #[cultcache(key = 65535)] b: String }");
        for source in [
            "struct S { #[cultcache(key = 65536)] a: String }",
            "struct S { #[cultcache(key = 4294967296)] a: String }",
            "struct S { #[cultcache(key = 0x10000)] a: String }",
        ] {
            let message = slots_error(source);
            assert!(message.contains("outside 0..=65535"), "{source}: {message}");
        }
    }

    fn slots_error_free(source: &str) {
        let input: DeriveInput = syn::parse_str(source).expect("the fixture parses");
        named_slots(input.data, &input.ident, "CultSlots").expect("the fixture is accepted");
    }
    fn entry_error(source: &str) -> String {
        let input: DeriveInput = syn::parse_str(source).expect("the fixture parses");
        database_entry_codec(input).expect_err("the fixture is refused").to_string()
    }

    fn entry_tokens(source: &str) -> String {
        let input: DeriveInput = syn::parse_str(source).expect("the fixture parses");
        database_entry_codec(input).expect("the fixture is accepted").to_string().replace(' ', "")
    }

    #[test]
    fn name_index_and_global_generate_the_lookup_surface() {
        let tokens = entry_tokens(
            r#"#[cultcache(type = "t", global)] struct S {
                #[cultcache(key = 0, name)] label: String,
                #[cultcache(key = 1, index)] code: String,
                #[cultcache(key = 2, index = "sku")] stock: Option<String>,
            }"#,
        );
        assert!(tokens.contains("constGLOBAL:bool=true"), "{tokens}");
        assert!(tokens.contains("fncult_name"), "{tokens}");
        assert!(tokens.contains("(\"code\","), "{tokens}");
        assert!(tokens.contains("(\"sku\","), "{tokens}");
    }

    #[test]
    fn a_record_without_lookups_generates_none_of_them() {
        let tokens = entry_tokens(r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0)] a: String }"#);
        assert!(tokens.contains("constGLOBAL:bool=false"), "{tokens}");
        assert!(!tokens.contains("fncult_name") && !tokens.contains("UNIQUE_INDEXES"), "{tokens}");
    }

    // ResolveIndexAlias: a blank alias is the member's name.
    #[test]
    fn a_blank_index_alias_is_the_member_name() {
        let tokens = entry_tokens(
            r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, index = "  ")] code: String }"#,
        );
        assert!(tokens.contains("(\"code\","), "{tokens}");
    }

    #[test]
    fn two_names_are_refused_for_that_reason() {
        let message = entry_error(
            r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, name)] a: String, #[cultcache(key = 1, name)] b: String }"#,
        );
        assert!(message.contains("more than one member"), "{message}");
    }

    // D10: two members that declare one alias; a bare index is the member name, so it collides with an explicit alias of it.
    #[test]
    fn two_members_with_one_index_alias_are_refused_for_that_reason() {
        let message = entry_error(
            r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, index = "k")] a: String, #[cultcache(key = 1, index = "k")] b: String }"#,
        );
        assert!(message.contains("both declare index alias \"k\""), "{message}");
        let message = entry_error(
            r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, index)] a: String, #[cultcache(key = 1, index = "a")] b: String }"#,
        );
        assert!(message.contains("both declare index alias \"a\""), "{message}");
    }

    #[test]
    fn a_repeated_lookup_attribute_is_refused() {
        let message = entry_error(
            r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, name, name)] a: String }"#,
        );
        assert!(message.contains("repeated `name`"), "{message}");
        let message = entry_error(
            r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, index, index = "x")] a: String }"#,
        );
        assert!(message.contains("repeated `index`"), "{message}");
        let message = entry_error(r#"#[cultcache(type = "t", global, global)] struct S { #[cultcache(key = 0)] a: String }"#);
        assert!(message.contains("repeated `global`"), "{message}");
    }

    // Only a DatabaseEntry is looked up: a nested slot record carrying the attributes is refused as before.
    #[test]
    fn lookup_attributes_are_refused_on_a_slots_record() {
        let message = slots_error(r#"struct S { #[cultcache(key = 0, name)] a: String }"#);
        assert!(message.contains("unsupported field cultcache attribute"), "{message}");
        let message = slots_error(r#"struct S { #[cultcache(key = 0, index)] a: String }"#);
        assert!(message.contains("unsupported field cultcache attribute"), "{message}");
    }


    #[test]
    fn type_name_is_given_once_and_not_blank() {
        for source in [
            r#"#[cultcache(type = "t", type_name = "")] struct S { #[cultcache(key = 0)] a: String }"#,
            r#"#[cultcache(type = "t", type_name = " ")] struct S { #[cultcache(key = 0)] a: String }"#,
            r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, type_name = "")] a: String }"#,
        ] {
            let message = entry_error(source);
            assert!(message.contains("not blank"), "{source}: {message}");
        }
        let message = entry_error(r#"#[cultcache(type = "t", type_name = "A", type_name = "B")] struct S { #[cultcache(key = 0)] a: String }"#);
        assert!(message.contains("repeated `type_name`"), "{message}");
        let message = entry_error(r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, type_name = "A", type_name = "B")] a: String }"#);
        assert!(message.contains("repeated `type_name`"), "{message}");
    }

    #[test]
    fn a_field_type_name_is_refused_on_a_slots_record() {
        let message = slots_error(r#"struct S { #[cultcache(key = 0, type_name = "System.Guid")] a: String }"#);
        assert!(message.contains("unsupported field cultcache attribute"), "{message}");
    }

    #[test]
    fn a_type_level_type_name_emits_the_impl_on_every_derive() {
        let input: DeriveInput = syn::parse_str(r#"#[cultcache(type_name = "Ns.S")] struct S { #[cultcache(key = 0)] a: String }"#).unwrap();
        let tokens = cult_slots_codec(input).unwrap().to_string().replace(' ', "");
        assert!(tokens.contains("CultTypeNameforS") && tokens.contains("\"Ns.S\""), "{tokens}");
        let input: DeriveInput = syn::parse_str(r#"#[cultcache(type_name = "Ns.U")] enum U { #[cultcache(key = 0)] A }"#).unwrap();
        let tokens = union_codec(input).unwrap().to_string().replace(' ', "");
        assert!(tokens.contains("CultTypeNameforU") && tokens.contains("\"Ns.U\""), "{tokens}");
        let tokens = entry_tokens(r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0)] a: String }"#);
        assert!(!tokens.contains("CultTypeNamefor"), "{tokens}");
    }

    #[test]
    fn member_rows_are_pascal_cased_and_follow_the_attributes() {
        let tokens = entry_tokens(
            r#"#[cultcache(type = "t")] struct S {
                #[cultcache(key = 0, name)] r#type_label: String,
                #[cultcache(key = 2, bytes)] raw_bytes: Vec<u8>,
                #[cultcache(key = 1, index = "sku", type_name = "System.Guid")] ident: String,
            }"#,
        );
        assert!(tokens.contains("\"TypeLabel\"") && tokens.contains("\"RawBytes\"") && tokens.contains("\"Ident\""), "{tokens}");
        assert!(tokens.contains("\"System.Byte[]\"") && tokens.contains("\"System.Guid\""), "{tokens}");
        assert!(tokens.find("\"TypeLabel\"").unwrap() < tokens.find("\"Ident\"").unwrap(), "key order: {tokens}");
        assert!(tokens.find("\"Ident\"").unwrap() < tokens.find("\"RawBytes\"").unwrap(), "key order: {tokens}");
    }


    #[test]
    fn a_type_level_attribute_other_than_type_name_is_refused_on_slots_and_unions() {
        let message = slots_result(r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0)] a: String }"#).unwrap_err().to_string();
        assert!(message.contains("unsupported cultcache attribute"), "{message}");
        let input: DeriveInput = syn::parse_str(r#"#[cultcache(global)] enum U { #[cultcache(key = 0)] A }"#).unwrap();
        let message = union_codec(input).unwrap_err().to_string();
        assert!(message.contains("unsupported cultcache attribute"), "{message}");
    }

    #[test]
    fn an_explicit_type_name_wins_over_bytes_and_bytes_names_a_byte_array() {
        let tokens = entry_tokens(r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, bytes, type_name = "Ns.Blob")] a: Vec<u8> }"#);
        assert!(tokens.contains("\"Ns.Blob\"") && !tokens.contains("\"System.Byte[]\""), "{tokens}");
        let tokens = entry_tokens(r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, bytes)] a: Vec<u8> }"#);
        assert!(tokens.contains("\"System.Byte[]\""), "{tokens}");
    }

    #[test]
    fn schema_version_emits_option_some_and_rejects_blank_or_repeated() {
        let tokens = entry_tokens(r#"#[cultcache(type = "t", version = "t.v2")] struct S { #[cultcache(key = 0)] a: String }"#);
        assert!(
            tokens.contains("constSCHEMA_VERSION:::std::option::Option<&'staticstr>=::std::option::Option::Some(\"t.v2\")"),
            "{tokens}"
        );
        let omitted = entry_tokens(r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0)] a: String }"#);
        assert!(!omitted.contains("SCHEMA_VERSION"), "{omitted}");
        for source in [
            r#"#[cultcache(type = "t", version = "")] struct S { #[cultcache(key = 0)] a: String }"#,
            r#"#[cultcache(type = "t", version = "   ")] struct S { #[cultcache(key = 0)] a: String }"#,
        ] {
            let message = entry_error(source);
            assert!(message.contains("not blank"), "{source}: {message}");
        }
        for source in [
            r#"#[cultcache(type = "t", version = "v1", version = "v2")] struct S { #[cultcache(key = 0)] a: String }"#,
            r#"#[cultcache(type = "t", version = "v1")] #[cultcache(version = "v2")] struct S { #[cultcache(key = 0)] a: String }"#,
        ] {
            let message = entry_error(source);
            assert!(message.contains("repeated `version`"), "{source}: {message}");
        }
    }

    #[test]
    fn validate_is_accepted_on_entry_and_slots_and_refused_on_union() {
        let entry_tokens = entry_tokens(
            r#"#[cultcache(type = "t", validate = "Self::validate")] struct S { #[cultcache(key = 0)] a: String }"#,
        );
        assert!(entry_tokens.contains("Self::validate(__value).map_err(::serde::de::Error::custom)"), "{entry_tokens}");

        let input: DeriveInput = syn::parse_str(
            r#"#[cultcache(validate = "crate::check_slots")] struct S { #[cultcache(key = 0)] a: String }"#,
        ).unwrap();
        let slots_tokens = cult_slots_codec(input).unwrap().to_string().replace(' ', "");
        assert!(slots_tokens.contains("crate::check_slots(__value).map_err(::serde::de::Error::custom)"), "{slots_tokens}");

        let input: DeriveInput = syn::parse_str(
            r#"#[cultcache(validate = "Self::validate")] enum U { #[cultcache(key = 0)] A }"#,
        ).unwrap();
        let union_msg = union_codec(input).unwrap_err().to_string();
        assert!(union_msg.contains("unsupported cultcache attribute"), "{union_msg}");

        for source in [
            r#"#[cultcache(type = "t", validate = "")] struct S { #[cultcache(key = 0)] a: String }"#,
            r#"#[cultcache(type = "t", validate = "   ")] struct S { #[cultcache(key = 0)] a: String }"#,
        ] {
            let message = entry_error(source);
            assert!(message.contains("not blank"), "{source}: {message}");
        }

        let bad_path = entry_error(r#"#[cultcache(type = "t", validate = "not a path")] struct S { #[cultcache(key = 0)] a: String }"#);
        assert!(bad_path.contains("must be a Rust path"), "{bad_path}");

        let repeated_entry = entry_error(
            r#"#[cultcache(type = "t", validate = "a", validate = "b")] struct S { #[cultcache(key = 0)] a: String }"#,
        );
        assert!(repeated_entry.contains("repeated `validate`"), "{repeated_entry}");

        let repeated_slots = slots_result(
            r#"#[cultcache(validate = "a")] #[cultcache(validate = "b")] struct S { #[cultcache(key = 0)] a: String }"#,
        ).unwrap_err().to_string();
        assert!(repeated_slots.contains("repeated `validate`"), "{repeated_slots}");
    }

    #[test]
    fn default_fn_emits_unwrap_or_else_and_rejects_blank_bad_path_or_repeated() {
        let tokens = entry_tokens(
            r#"#[cultcache(type = "t")] struct S { #[cultcache(key = 0, default = "Self::def_a")] a: i32, #[cultcache(key = 1, default)] b: String }"#,
        );
        assert!(tokens.contains("unwrap_or_else(Self::def_a)"), "{tokens}");
        assert!(tokens.contains("unwrap_or_default()"), "{tokens}");

        for source in [
            r#"struct S { #[cultcache(key = 0, default = "")] a: i32 }"#,
            r#"struct S { #[cultcache(key = 0, default = "   ")] a: i32 }"#,
        ] {
            let msg = slots_error(source);
            assert!(msg.contains("not blank"), "{source}: {msg}");
        }
        let bad_path = slots_error(r#"struct S { #[cultcache(key = 0, default = "not a path")] a: i32 }"#);
        assert!(bad_path.contains("must be a Rust path"), "{bad_path}");

        let repeated = slots_error(r#"struct S { #[cultcache(key = 0, default, default = "f")] a: i32 }"#);
        assert!(repeated.contains("repeated `default`"), "{repeated}");
    }
}
