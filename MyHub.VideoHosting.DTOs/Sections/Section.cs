using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// A typed content block. A Page's document is an ordered <c>Section[]</c> serialized to a single
    /// jsonb column (System.Text.Json polymorphic, "type" discriminator) — typed contracts in code +
    /// flexible storage on disk, so adding a block type needs NO schema migration. Mirrors the
    /// MyHubSettings pattern (typed model ⇄ JSON), NOT a generic key-value bag.
    ///
    /// L1 ships three derived types. L3 extends this set (FeatureGrid, Pricing, Testimonials, FAQ,
    /// Footer, VideoShowcase, …) by adding a class + a [JsonDerivedType] line here + a Razor partial —
    /// no migration.
    /// </summary>
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
    [JsonDerivedType(typeof(HeroSection), "hero")]
    [JsonDerivedType(typeof(RichTextSection), "richText")]
    [JsonDerivedType(typeof(CtaBannerSection), "ctaBanner")]
    [JsonDerivedType(typeof(FeatureGridSection), "featureGrid")]
    [JsonDerivedType(typeof(PricingSection), "pricing")]
    [JsonDerivedType(typeof(TestimonialsSection), "testimonials")]
    [JsonDerivedType(typeof(FaqSection), "faq")]
    [JsonDerivedType(typeof(FooterSection), "footer")]
    [JsonDerivedType(typeof(LogoStripSection), "logoStrip")]
    [JsonDerivedType(typeof(GallerySection), "gallery")]
    [JsonDerivedType(typeof(VideoShowcaseSection), "videoShowcase")]
    [JsonDerivedType(typeof(EmbedSection), "embed")]
    [JsonDerivedType(typeof(TilesSection), "tiles")]
    [JsonDerivedType(typeof(SeparatorSection), "separator")]
    [JsonDerivedType(typeof(CalloutSection), "callout")]
    [JsonDerivedType(typeof(CourseOfferSection), "courseOffer")]
    [JsonDerivedType(typeof(InstructorSection), "instructor")]
    [JsonDerivedType(typeof(CurriculumSection), "curriculum")]
    [JsonDerivedType(typeof(FactsRowSection), "factsRow")]
    [JsonDerivedType(typeof(CardGridSection), "cardGrid")]
    [JsonDerivedType(typeof(PriceTiersSection), "priceTiers")]
    [JsonDerivedType(typeof(SectionBandSection), "sectionBand")]
    [JsonDerivedType(typeof(InquiryFormSection), "inquiryForm")]
    [JsonDerivedType(typeof(ColumnsSection), "columns")]
    [JsonDerivedType(typeof(LibraryPreviewSection), "libraryPreview")]
    [JsonDerivedType(typeof(ImageSection), "image")]
    public abstract class Section
    {
        /// <summary>Optional element id, so a link can scroll here ("#zapis"). Unique within the page.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AnchorId { get; set; }

        /// <summary>Optional presentation options, JSON "appearance" ("style" is taken by the separator) (background, padding, alignment, width). Null = the token look.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SectionStyle? Appearance { get; set; }
    }
}
