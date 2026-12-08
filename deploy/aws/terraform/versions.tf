terraform {
  required_version = ">= 1.9"
  required_providers {
    aws     = { source = "hashicorp/aws", version = "~> 6.0" }
    archive = { source = "hashicorp/archive", version = "~> 2.7" }
    random  = { source = "hashicorp/random", version = "~> 3.7" }
  }
  # backend "s3" { bucket = "<state-bucket>" key = "urlshortener/prod.tfstate" region = "us-east-1" use_lockfile = true }
}

provider "aws" {
  alias  = "primary"
  region = var.primary_region
  default_tags { tags = local.tags }
}

provider "aws" {
  alias  = "secondary"
  region = var.secondary_region
  default_tags { tags = local.tags }
}

# CloudFront, its WAF web ACL, ACM certificate for the distribution and ARC live in us-east-1.
provider "aws" {
  alias  = "global"
  region = "us-east-1"
  default_tags { tags = local.tags }
}
