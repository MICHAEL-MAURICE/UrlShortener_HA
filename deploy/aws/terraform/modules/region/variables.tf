variable "name" { type = string }
variable "region" { type = string }
variable "is_primary" { type = bool }
variable "region_slot" { type = number }
variable "vpc_cidr" { type = string }
variable "images" { type = object({ redirect = string, api = string, worker = string }) }
variable "certificate_arn" { type = string }
variable "dynamodb_table_name" { type = string }
variable "dynamodb_table_arn" { type = string }
variable "aurora_global_id" { type = string }
variable "public_base_url" { type = string }
variable "edge_secret_arn" { type = string }
variable "visitor_hash_secret_arn" { type = string }
variable "edge_max_ttl_seconds" { type = number }
variable "cloudfront_distribution" { type = string }
variable "arc_routing_control_arn" { type = string }
variable "arc_cluster_endpoints" { type = list(string) }
variable "redirect_capacity" { type = object({ min = number, max = number }) }
variable "api_capacity" { type = object({ min = number, max = number }) }
variable "worker_capacity" { type = object({ min = number, max = number }) }
variable "datastore_sizing" {
  type = object({
    cache_node_type       = string
    cache_shards          = number
    cache_replicas        = number
    aurora_instance_class = string
    msk_instance_type     = string
    msk_volume_gb         = number
  })
}
variable "alarm_sns_topic_arn" {
  type    = string
  default = null
}
